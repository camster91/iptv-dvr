using System.Globalization;
using Dvr.Core;

namespace Dvr.Host;

internal sealed record BackupGuideRequest(string SourceId, string Name, string Url);

// Extra TV guides next to the provider's own. They are read on every guide update to fill gaps and correct times,
// and carry on alone when the provider's guide can't be read.
internal static class BackupGuides
{
    internal const int Most = 4;
    private const long Hour = 3_600_000;
    internal sealed record Read(string Id, IReadOnlyList<CatalogImporter.GuideItem> Items, IReadOnlyList<GuideMatch.Station> Stations);

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS backup_guides(id TEXT PRIMARY KEY,source_id TEXT NOT NULL,name TEXT NOT NULL,url_ref TEXT NOT NULL,created_ms INTEGER NOT NULL,
          last_ok_ms INTEGER,last_try_ms INTEGER,error TEXT,stations INTEGER NOT NULL DEFAULT 0,filled INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS guide_health(source_id TEXT PRIMARY KEY,through_ms INTEGER,usual_ms INTEGER NOT NULL DEFAULT 0,checked_ms INTEGER NOT NULL,main_error TEXT,fixed INTEGER NOT NULL DEFAULT 0);
        """);

    internal static object Report(DvrStore store) => new
    {
        items = store.Db.Query("""
            SELECT b.*,s.name AS source_name FROM backup_guides b JOIN sources s ON s.id=b.source_id ORDER BY s.name,b.created_ms,b.id
            """).Select(r => new { id = r["id"], sourceId = r["source_id"], sourceName = r["source_name"], name = r["name"], lastOkMs = r["last_ok_ms"], lastTryMs = r["last_try_ms"],
                error = r["error"], stations = r["stations"], filled = r["filled"] }).ToArray(),
        guides = store.Db.Query("SELECT h.*,s.name FROM guide_health h JOIN sources s ON s.id=h.source_id WHERE s.enabled=1 ORDER BY s.name")
            .Select(r => new { sourceId = r["source_id"], name = r["name"], throughMs = r["through_ms"], timesCorrected = r["fixed"], onBackup = r["main_error"] is not null }).ToArray()
    };

    internal static async Task<object> AddAsync(DvrStore store, BackupGuideRequest request, bool allowLoopback, CancellationToken ct)
    {
        var name = request.Name?.Trim() ?? "";
        if (name.Length is < 1 or > 100 || name.Any(char.IsControl)) throw new FindException(422, "invalid-source-name");
        try { InputPolicy.ParseSourceUrl(request.Url, allowLoopback); }
        catch (ArgumentException ex) { throw new FindException(422, ex.Message); }
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sources WHERE id=? AND playlist_ref IS NOT NULL)", request.SourceId) == 0) throw new FindException(404, "provider-not-found");
        using var gate = await store.LockSourceAsync(request.SourceId, ct);
        if (store.Db.Scalar<long>("SELECT COUNT(*) FROM backup_guides WHERE source_id=?", request.SourceId) >= Most) throw new FindException(409, "backup-guide-limit");
        var id = Guid.NewGuid().ToString("N");
        var secret = store.Secrets.PrepareDatabaseSecret("backup-guide-" + id, request.Url);
        store.Db.Transaction(() =>
        {
            store.Secrets.CommitPrepared(secret);
            store.Db.Execute("INSERT INTO backup_guides(id,source_id,name,url_ref,created_ms) VALUES(?,?,?,?,?)", id, request.SourceId, name, secret.Reference, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        });
        return Report(store);
    }

    internal static async Task<object> RemoveAsync(DvrStore store, string id, CancellationToken ct)
    {
        var sourceId = store.Db.Scalar<string>("SELECT source_id FROM backup_guides WHERE id=?", id) ?? throw new FindException(404, "backup-guide-not-found");
        using var gate = await store.LockSourceAsync(sourceId, ct);
        store.Db.Transaction(() =>
        {
            var reference = store.Db.Scalar<string>("SELECT url_ref FROM backup_guides WHERE id=?", id);
            store.Db.Execute("DELETE FROM backup_guides WHERE id=?", id);
            if (reference is not null) store.DeleteSecretIfUnreferenced(reference);
        });
        return Report(store);
    }

    internal static bool Any(DvrStore store, string sourceId) => store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM backup_guides WHERE source_id=?)", sourceId) == 1;

    // Reads every backup guide of this provider. One that fails is noted and skipped. fetch saves an address to a file.
    internal static async Task<IReadOnlyList<Read>> ReadAsync(DvrStore store, string sourceId, FeedIdentity.Plan plan, IReadOnlyList<GuideMatch.Station> known,
        bool allowLoopback, Func<Uri, string, CancellationToken, Task> fetch, CancellationToken ct)
    {
        var result = new List<Read>();
        foreach (var row in store.Db.Query("SELECT id,url_ref FROM backup_guides WHERE source_id=? ORDER BY created_ms,id", sourceId))
        {
            var id = (string)row["id"]!; var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var folder = Path.Combine(store.StateRoot, "guide-work"); var file = Path.Combine(folder, id + ".xml");
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromMinutes(15));
            try
            {
                Directory.CreateDirectory(folder);
                await fetch(InputPolicy.ParseSourceUrl(store.Secrets.Get((string)row["url_ref"]!), allowLoopback), file, budget.Token);
                // First who is in it, then only the listings of stations we have.
                var stations = new GuideMatch.Stations();
                await using (var first = File.OpenRead(file)) await CatalogImporter.ParseXmlTvAsync(first, [], budget.Token, stations: stations);
                var useful = stations.Useful();
                var map = Match(plan, known, useful);
                CatalogImporter.GuideItem[] listings;
                await using (var second = File.OpenRead(file)) listings = await CatalogImporter.ParseXmlTvAsync(second, map.Keys.ToHashSet(StringComparer.Ordinal), budget.Token);
                var items = listings.SelectMany(x => map[x.Channel].Select(key => x with { Channel = key })).ToArray();
                store.Db.Execute("UPDATE backup_guides SET last_ok_ms=?,last_try_ms=?,error=NULL,stations=? WHERE id=?", now, now, map.Values.SelectMany(x => x).Distinct().Count(), id);
                result.Add(new(id, items, useful));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not (NativeSqliteException or LibraryCommandRefusal or LibraryCommandOutcomeUnknown))
            { store.Db.Execute("UPDATE backup_guides SET last_try_ms=?,error=? WHERE id=?", now, ImportFailure.Code(ex), id); }
            finally { try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
        return result;
    }

    // Which of our stations each station of the backup guide stands for. Only certain matches count.
    internal static Dictionary<string, List<string>> Match(FeedIdentity.Plan plan, IReadOnlyList<GuideMatch.Station> known, IReadOnlyList<GuideMatch.Station> theirs)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (theirs.Count == 0) return map;
        var byKey = theirs.Select(s => s.Key).Distinct(StringComparer.Ordinal).GroupBy(k => k, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var names = known.GroupBy(s => s.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(s => s.Name).Where(n => n.Any(char.IsLetter)).Take(3).ToArray(), StringComparer.Ordinal);
        var index = new GuideMatch.Index(theirs);
        foreach (var station in plan.Feeds.Where(f => !string.IsNullOrEmpty(f.GuideKey)).GroupBy(f => f.GuideKey!, StringComparer.Ordinal))
        {
            string? found = null;
            // Names like "cnn.us" mean the same everywhere; plain numbers differ from guide to guide unless the owner picked one.
            if (byKey.TryGetValue(station.Key, out var same) && (station.Key.Any(char.IsLetter) || station.Any(f => f.AssignedGuide == station.Key) && !names.ContainsKey(station.Key))) found = same;
            else
            {
                var sure = station.Select(f => f.Presentations[0].Name).Concat(names.GetValueOrDefault(station.Key) ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Take(6)
                    .Select(name => index.Suggest(new GuideMatch.Unguided(station.Key, name, null))).Where(s => s.Count > 0 && s[0].Sure).Select(s => s[0].Key).Distinct(StringComparer.Ordinal).ToArray();
                if (sure.Length == 1) found = sure[0];
            }
            if (found is null) continue;
            if (!map.TryGetValue(found, out var keys)) map[found] = keys = [];
            keys.Add(station.Key);
        }
        return map;
    }

    // What the DVR already knew, for when the provider's guide can't be read today.
    internal static CatalogImporter.GuideItem[] Kept(NativeSqlite db, string sourceId, long now) => db.Query("""
        SELECT g.guide_key,a.* FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id
        WHERE g.source_id=? AND a.current=1 AND a.end_ms>? AND NOT EXISTS(SELECT 1 FROM guide_blocks b WHERE b.source_id=g.source_id AND b.guide_key=g.guide_key AND b.title=a.title)
        """, sourceId, now).Select(r => new CatalogImporter.GuideItem((string)r["guide_key"]!, (string)r["title"]!,
            DateTimeOffset.FromUnixTimeMilliseconds((long)r["start_ms"]!), DateTimeOffset.FromUnixTimeMilliseconds((long)r["end_ms"]!), r["episode_key"] as string, (string)r["category"]!,
            r["subtitle"] as string, r["description"] as string, (int?)(r["season_number"] as long?), (int?)(r["episode_number"] as long?), r["original_air_date"] as string,
            r["is_new"] is long n ? n == 1 : null, r["is_repeat"] is long p ? p == 1 : null)).ToArray();

    // How far ahead the guide reaches: the point where half of the stations have run out.
    internal static long? Through(IEnumerable<CatalogImporter.GuideItem> items)
    {
        var ends = items.GroupBy(x => x.Channel, StringComparer.Ordinal).Select(g => g.Max(x => x.End.ToUnixTimeMilliseconds())).Order().ToArray();
        return ends.Length == 0 ? null : ends[ends.Length / 2];
    }

    internal static void Save(NativeSqlite db, string sourceId, MergedGuide merged, string? mainError, long now)
    {
        foreach (var (id, count) in merged.Filled) db.Execute("UPDATE backup_guides SET filled=? WHERE id=?", count, id);
        var through = Through(merged.Items); var length = Math.Max(0, (through ?? now) - now);
        // The usual length drops slowly, so a guide that keeps shrinking is noticed.
        var usual = Math.Max(length, (long)((db.Scalar<long?>("SELECT usual_ms FROM guide_health WHERE source_id=?", sourceId) ?? 0) * 0.98));
        db.Execute("""
            INSERT INTO guide_health(source_id,through_ms,usual_ms,checked_ms,main_error,fixed) VALUES(?,?,?,?,?,?)
            ON CONFLICT(source_id) DO UPDATE SET through_ms=excluded.through_ms,usual_ms=excluded.usual_ms,checked_ms=excluded.checked_ms,main_error=excluded.main_error,fixed=excluded.fixed
            """, sourceId, through, usual, now, mainError, merged.Fixed);
    }

    internal static IReadOnlyList<HealthWarning> Warnings(DvrStore store, DateTimeOffset utc)
    {
        var now = utc.ToUnixTimeMilliseconds(); var list = new List<HealthWarning>(); var zone = HomeTime.Zone;
        foreach (var row in store.Db.Query("""
            SELECT s.id,s.name,s.last_import_ms,s.last_import_error,h.through_ms,h.usual_ms,h.main_error FROM sources s LEFT JOIN guide_health h ON h.source_id=s.id
            WHERE s.enabled=1 AND s.playlist_ref IS NOT NULL AND s.epg_ref IS NOT NULL AND s.last_import_ms IS NOT NULL
            """))
        {
            var id = (string)row["id"]!; var name = (string)row["name"]!;
            if (row["through_ms"] is long through)
            {
                var left = through - now;
                if (left <= 0) list.Add(new($"guide-{id}-empty", true, $"The {name} TV guide has run out. New shows can't be booked until it updates."));
                // Some guides only ever reach two days ahead; for those that is normal.
                else if (left < Math.Min(72 * Hour, (long)row["usual_ms"]! * 6 / 10))
                {
                    var step = left < 24 * Hour ? 1 : left < 48 * Hour ? 2 : 3;
                    var day = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(through), zone).ToString("dddd h tt", CultureInfo.InvariantCulture);
                    list.Add(new($"guide-{id}-{step}", step == 1, $"The {name} TV guide runs out {day}. Update the guide, or add a backup guide in Settings."));
                }
            }
            var age = now - (long)row["last_import_ms"]!;
            if (age > 72 * Hour || age > 36 * Hour && row["last_import_error"] is not null)
                list.Add(new($"guide-{id}-old", false, $"The {name} TV guide hasn't updated for {Math.Round(age / (24.0 * Hour), 0, MidpointRounding.AwayFromZero)} days."));
            if (row["main_error"] is not null)
                list.Add(new($"guide-{id}-backup", false, $"The {name} TV guide couldn't be read, so your backup guide is filling in."));
        }
        foreach (var row in store.Db.Query("SELECT id,name FROM backup_guides WHERE error IS NOT NULL AND last_try_ms-COALESCE(last_ok_ms,created_ms)>?", 72 * Hour))
            list.Add(new($"backup-guide-{row["id"]}", false, $"Your backup guide {row["name"]} can't be read. Check its link in Settings."));
        return list;
    }
}
