using System.Text.RegularExpressions;

namespace Dvr.Host;

internal sealed record GuideMatchRequest(string GuideKey);

// Finds a guide listing for channels the provider left without one. It only suggests: a channel
// gets a new listing when the owner accepts it. An accepted match is remembered and applied on
// every guide update as if the provider had sent it, so booking and series work normally.
internal static partial class GuideMatch
{
    internal const int MaximumStations = 60_000;
    internal const int MaximumShown = 200;

    // One name (or channel number) a guide gives to a listing.
    internal sealed record Station(string Key, string Name);
    internal sealed record Unguided(string Id, string Name, string? Number);
    internal sealed record Suggestion(string Key, string Name, string Reason, bool Sure);

    // Collects the guide's own channel list while the listings are read.
    internal sealed class Stations
    {
        private readonly HashSet<Station> names = [];
        private readonly HashSet<string> listed = new(StringComparer.Ordinal);
        // Set when the guide held more than fits, and was kept only up to this moment.
        internal DateTimeOffset? Until { get; set; }
        internal void Add(string key, string name)
        {
            name = name.Trim();
            if (key.Length is > 0 and <= 512 && name.Length is > 0 and <= 200 && names.Count < MaximumStations * 2) names.Add(new(key, name));
        }
        internal void HasListings(string key) { if (listed.Count < MaximumStations * 2) listed.Add(key); }
        // Guide channels with no programmes are no use to anyone.
        internal IReadOnlyList<Station> Useful() => names.Where(x => listed.Contains(x.Key)).Take(MaximumStations).ToArray();
    }

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS guide_stations(source_id TEXT NOT NULL,guide_key TEXT NOT NULL,name TEXT NOT NULL,
          PRIMARY KEY(source_id,guide_key,name)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS guide_match_choices(channel_id TEXT PRIMARY KEY,source_id TEXT NOT NULL,guide_key TEXT,
          state TEXT NOT NULL CHECK(state IN ('accepted','dismissed')),decided_ms INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS guide_blocks(channel_id TEXT PRIMARY KEY,source_id TEXT NOT NULL,guide_key TEXT NOT NULL,
          title TEXT NOT NULL,created_ms INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS channel_numbers(channel_id TEXT PRIMARY KEY,number TEXT NOT NULL);
        """);

    internal static void SaveStations(NativeSqlite db, string sourceId, IReadOnlyList<Station> stations, CancellationToken ct)
    {
        db.Execute("DELETE FROM guide_stations WHERE source_id=?", sourceId);
        foreach (var station in stations)
        {
            ct.ThrowIfCancellationRequested();
            db.Execute("INSERT OR IGNORE INTO guide_stations(source_id,guide_key,name) VALUES(?,?,?)", sourceId, station.Key, station.Name);
        }
    }

    internal static Dictionary<string, string> Accepted(NativeSqlite db, string sourceId) =>
        db.Query("SELECT channel_id,guide_key FROM guide_match_choices WHERE source_id=? AND state='accepted' AND guide_key IS NOT NULL", sourceId)
            .ToDictionary(r => (string)r["channel_id"]!, r => (string)r["guide_key"]!, StringComparer.Ordinal);

    // The owner has confirmed these, so the "listed under another station" check must not undo them.
    internal static void KeepAccepted(NativeSqlite db, string sourceId) => db.Execute("""
        DELETE FROM guide_mapping_conflicts WHERE source_id=? AND channel_id IN (
          SELECT m.channel_id FROM guide_match_choices m JOIN channels c ON c.id=m.channel_id
          WHERE m.state='accepted' AND c.guide_key=m.guide_key AND c.guide_override_state='provider')
        """, sourceId);

    private const string UnguidedSql = """
        SELECT c.id,c.name,c.source_id,s.name AS source_name,n.number FROM channels c JOIN sources s ON s.id=c.source_id
        LEFT JOIN channel_numbers n ON n.channel_id=c.id
        WHERE s.enabled=1 AND c.enabled=1 AND c.catalog_state='active' AND c.last_seen_generation=s.catalog_generation
          AND c.guide_override_state='provider'
          AND NOT EXISTS(SELECT 1 FROM guide_match_choices m WHERE m.channel_id=c.id)
          AND (EXISTS(SELECT 1 FROM guide_blocks b WHERE b.channel_id=c.id AND b.guide_key=c.guide_key)
            OR NOT EXISTS(SELECT 1 FROM source_guides g JOIN guide_airings a ON a.guide_id=g.id
              WHERE g.source_id=c.source_id AND g.guide_key=c.guide_key AND a.current=1 AND a.end_ms>?))
        """;

    internal static object Review(DvrStore store)
    {
        var (unguided, found) = Find(store);
        var accepted = store.Db.Query("""
            SELECT m.channel_id,c.name,s.name AS source_name,m.guide_key,c.guide_key IS m.guide_key AS applied,
              (SELECT MIN(x.name) FROM guide_stations x WHERE x.source_id=m.source_id AND x.guide_key=m.guide_key) AS guide_name
            FROM guide_match_choices m JOIN channels c ON c.id=m.channel_id JOIN sources s ON s.id=c.source_id
            WHERE m.state='accepted' ORDER BY m.decided_ms DESC LIMIT 200
            """).Select(r => new { channelId = r["channel_id"], channelName = r["name"], sourceName = r["source_name"],
                guideName = r["guide_name"] ?? r["guide_key"], applied = (long)r["applied"]! == 1 }).ToArray();
        return new
        {
            unguided, matched = found.Count, sure = found.Count(x => x.Choices[0].Sure),
            // Without a guide update since this feature arrived there is nothing to match against yet.
            needsGuideUpdate = store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM guide_stations)") == 0,
            items = found.OrderByDescending(x => x.Choices[0].Sure).ThenBy(x => x.Channel.Name, StringComparer.OrdinalIgnoreCase).Take(MaximumShown).Select(x => new
            {
                channelId = x.Channel.Id, channelName = x.Channel.Name, sourceName = x.Source,
                choices = x.Choices.Select(c => new { guideKey = c.Key, guideName = c.Name, reason = c.Reason, sure = c.Sure })
            }),
            accepted
        };
    }

    private static (int Unguided, List<(Unguided Channel, string SourceId, string Source, IReadOnlyList<Suggestion> Choices)> Found) Find(DvrStore store)
    {
        var rows = store.Db.Query(UnguidedSql, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var found = new List<(Unguided, string, string, IReadOnlyList<Suggestion>)>();
        foreach (var source in rows.GroupBy(r => (string)r["source_id"]!))
        {
            var index = new Index(store.Db.Query("SELECT guide_key,name FROM guide_stations WHERE source_id=?", source.Key)
                .Select(r => new Station((string)r["guide_key"]!, (string)r["name"]!)));
            foreach (var row in source)
            {
                var channel = new Unguided((string)row["id"]!, (string)row["name"]!, row["number"] as string);
                var choices = index.Suggest(channel);
                if (choices.Count > 0) found.Add((channel, source.Key, (string)row["source_name"]!, choices));
            }
        }
        return (rows.Count, found);
    }

    internal static async Task<bool> AcceptAsync(DvrStore store, string channelId, string guideKey, CancellationToken ct)
    {
        var sourceId = store.Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?", channelId) ?? throw new FindException(404, "channel-not-found");
        using var gate = await store.LockSourceAsync(sourceId, ct);
        return store.Db.Transaction(() =>
        {
            if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM guide_stations WHERE source_id=? AND guide_key=?)", sourceId, guideKey) == 0)
                throw new FindException(404, "guide-listing-not-found");
            RequireNoBookings(store.Db, channelId);
            return Accept(store.Db, sourceId, channelId, guideKey, ct);
        });
    }

    // Accepts every match that is certain. Channels with a booking are left for later.
    internal static async Task<int> AcceptSureAsync(DvrStore store, CancellationToken ct)
    {
        var count = 0;
        foreach (var source in Find(store).Found.Where(x => x.Choices[0].Sure).GroupBy(x => x.SourceId))
        {
            using var gate = await store.LockSourceAsync(source.Key, ct);
            count += store.Db.Transaction(() =>
            {
                var done = 0;
                foreach (var item in source.Where(x => !HasBookings(store.Db, x.Channel.Id)))
                { Accept(store.Db, source.Key, item.Channel.Id, item.Choices[0].Key, ct, check: false); done++; }
                if (done > 0) Recheck(store.Db, source.Key, ct);
                return done;
            });
        }
        return count;
    }

    // Returns whether the listings are already here; otherwise they arrive with the next guide update.
    private static bool Accept(NativeSqlite db, string sourceId, string channelId, string guideKey, CancellationToken ct, bool check = true)
    {
        db.Execute("""
            INSERT INTO guide_match_choices(channel_id,source_id,guide_key,state,decided_ms) VALUES(?,?,?,'accepted',?)
            ON CONFLICT(channel_id) DO UPDATE SET guide_key=excluded.guide_key,state='accepted',decided_ms=excluded.decided_ms
            """, channelId, sourceId, guideKey, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        db.Execute("DELETE FROM guide_blocks WHERE channel_id=?", channelId);
        if (db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM source_guides g JOIN sources s ON s.id=g.source_id WHERE s.id=? AND g.guide_key=? AND g.generation=s.catalog_generation)", sourceId, guideKey) == 0)
            return false;
        Assign(db, sourceId, channelId, guideKey, ct, check);
        return true;
    }

    internal static async Task DismissAsync(DvrStore store, string channelId, CancellationToken ct)
    {
        var sourceId = store.Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?", channelId) ?? throw new FindException(404, "channel-not-found");
        using var gate = await store.LockSourceAsync(sourceId, ct);
        store.Db.Execute("INSERT INTO guide_match_choices(channel_id,source_id,guide_key,state,decided_ms) VALUES(?,?,NULL,'dismissed',?) ON CONFLICT(channel_id) DO NOTHING",
            channelId, sourceId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    internal static async Task UndoAsync(DvrStore store, string channelId, CancellationToken ct)
    {
        var sourceId = store.Db.Scalar<string>("SELECT source_id FROM guide_match_choices WHERE channel_id=?", channelId) ?? throw new FindException(404, "guide-match-not-found");
        using var gate = await store.LockSourceAsync(sourceId, ct);
        store.Db.Transaction(() =>
        {
            RequireNoBookings(store.Db, channelId);
            store.Db.Execute("DELETE FROM guide_match_choices WHERE channel_id=?", channelId);
            // The provider's own entry is kept with the channel, so it can be put back.
            var original = store.Db.Scalar<string>("""
                SELECT p.guide_key FROM feed_presentations p JOIN channels c ON c.id=p.channel_id AND p.generation=c.last_seen_generation
                WHERE c.id=? ORDER BY p.rowid LIMIT 1
                """, channelId);
            Assign(store.Db, sourceId, channelId, original, ct);
        });
    }

    internal static void Assign(NativeSqlite db, string sourceId, string channelId, string? guideKey, CancellationToken ct, bool check = true)
    {
        db.Execute("UPDATE channels SET guide_key=?,suggested_guide_key=?,version=version+1 WHERE id=? AND source_id=? AND guide_override_state='provider'",
            guideKey, guideKey, channelId, sourceId);
        if (check) Recheck(db, sourceId, ct);
    }

    private static void Recheck(NativeSqlite db, string sourceId, CancellationToken ct) =>
        GuideCollisionGuard.Rebuild(db, sourceId, db.Scalar<long>("SELECT catalog_generation FROM sources WHERE id=?", sourceId), ct);

    internal static bool HasBookings(NativeSqlite db, string channelId) =>
        db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs WHERE channel_id=? AND state IN ('scheduled','recording'))", channelId) == 1;
    // A booking is tied to the listing it was made from, so changing the listing would lose it.
    private static void RequireNoBookings(NativeSqlite db, string channelId)
    {
        if (HasBookings(db, channelId)) throw new FindException(409, "channel-has-bookings");
    }

    internal sealed class Index
    {
        private sealed record Entry(Station Station, string Name, string[] Words, string? Country);
        private readonly Entry[] entries;
        private readonly ILookup<string, int> byName, byCallSign, byNumber, byWord;

        internal Index(IEnumerable<Station> stations)
        {
            entries = stations.Select(s => new Entry(s, Exact(s.Name), Words(s.Name), Country(s.Name) ?? KeyCountry(s.Key))).ToArray();
            ILookup<string, int> By(Func<Entry, IEnumerable<string>> keys) => entries.SelectMany((e, i) => keys(e).Select(k => (k, i))).ToLookup(x => x.k, x => x.i, StringComparer.Ordinal);
            byName = By(e => e.Name.Length > 0 ? [e.Name] : []);
            byCallSign = By(e => StationCallSigns(e.Station));
            byNumber = By(e => NumberOnly().IsMatch(e.Station.Name) ? [e.Station.Name.Trim()] : []);
            byWord = By(e => e.Words.Distinct());
        }

        // Best first, at most three. "Sure" needs one clear answer from the same name or call sign.
        internal IReadOnlyList<Suggestion> Suggest(Unguided channel)
        {
            var country = Country(channel.Name);
            bool SameCountry(int i) => country is null || entries[i].Country is null || entries[i].Country == country;
            var results = new List<(string Reason, double Score, int Entry)>();
            var name = Exact(channel.Name);
            if (name.Length > 0) results.AddRange(byName[name].Select(i => ("same name", 4.0, i)));
            foreach (var sign in ChannelCallSigns(channel.Name)) results.AddRange(byCallSign[sign].Select(i => ("same call sign", 3.0, i)));
            var words = Words(channel.Name);
            var numbers = Numbers(words);
            if (channel.Number is { Length: > 0 } number)
                // A number alone proves little: the names must share a word too.
                foreach (var key in byNumber[number.Trim()].Select(i => entries[i].Station.Key).Distinct())
                    results.AddRange(words.Where(w => !w.All(char.IsDigit)).SelectMany(w => byWord[w]).Distinct()
                        .Where(i => entries[i].Station.Key == key).Select(i => ("same channel number", 2.0, i)));
            if (words.Length > 0 && results.Count == 0)
            {
                var rarest = words.Where(w => byWord[w].Any()).OrderBy(w => byWord[w].Count()).Take(2);
                foreach (var i in rarest.SelectMany(w => byWord[w].Take(500)).Distinct())
                {
                    var other = entries[i].Words;
                    if (!numbers.SetEquals(Numbers(other)) || Opposite(words, other)) continue;
                    var shared = words.Intersect(other).Count();
                    var alike = shared / (double)words.Union(other).Count();
                    if (alike >= 0.6) results.Add(("similar name", alike, i));
                }
            }
            // One line per listing, keeping its strongest reason and the name that earned it.
            var ranked = results.Where(r => SameCountry(r.Entry)).GroupBy(r => entries[r.Entry].Station.Key, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(r => r.Score).First())
                .OrderByDescending(r => r.Score).ThenByDescending(r => country is not null && entries[r.Entry].Country == country)
                .ThenBy(r => entries[r.Entry].Station.Key.Length).ThenBy(r => entries[r.Entry].Station.Key, StringComparer.Ordinal).Take(3).ToArray();
            if (ranked.Length == 0) return [];
            bool clear = ranked[0].Score >= 3 && (ranked.Length == 1 || ranked[1].Score < ranked[0].Score ||
                country is not null && entries[ranked[0].Entry].Country == country && entries[ranked[1].Entry].Country != country);
            return ranked.Select((r, i) =>
            {
                var station = entries[r.Entry].Station;
                return new Suggestion(station.Key, station.Name, r.Reason, i == 0 && clear);
            }).ToArray();
        }

        private static bool Opposite(string[] a, string[] b) =>
            a.Contains("EAST") && b.Contains("WEST") || a.Contains("WEST") && b.Contains("EAST");
        private static HashSet<string> Numbers(string[] words) => words.Where(w => w.All(char.IsDigit)).ToHashSet(StringComparer.Ordinal);
    }

    private static readonly HashSet<string> Quality = ["HD", "SD", "FHD", "UHD", "4K", "720P", "1080P", "1080I", "2160P", "HEVC", "H264", "H265", "RAW", "60FPS"];
    private static readonly HashSet<string> Filler = ["TV", "THE", "CHANNEL", "NETWORK"];
    private static readonly HashSet<string> NotCallSigns = ["WEST", "KIDS", "WILD", "CITY", "CLUB", "CAFE", "CARS", "COZY", "KISS"];

    internal static string DisplayName(string name)
    {
        var value = string.Join(' ', Prefix().Replace(Brackets().Replace(name, " "), "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return value.Length > 0 ? value : name.Trim();
    }

    // The name without country, picture quality and spacing: "US: TSN 1 HD (A)" and "TSN1" are the same.
    internal static string Exact(string name) => string.Concat(Split(name));
    private static string[] Words(string name) { var all = Split(name); var kept = all.Where(w => !Filler.Contains(w)).ToArray(); return kept.Length > 0 ? kept : all; }
    private static string[] Split(string name)
    {
        var value = Prefix().Replace(Brackets().Replace(name, " "), "").Replace("+", " PLUS ", StringComparison.Ordinal).Replace("&", " AND ", StringComparison.Ordinal).ToUpperInvariant();
        return Part().Matches(value).Select(m => m.Value).Where(w => !Quality.Contains(w)).ToArray();
    }

    internal static string? Country(string name) => Prefix().Match(name) is { Success: true } m ? Code(m.Groups[1].Value) : null;
    private static string? KeyCountry(string key) => KeySuffix().Match(key) is { Success: true } m ? Code(m.Groups[1].Value) : null;
    private static string Code(string value) => value.ToUpperInvariant() switch { "USA" => "US", "CAN" => "CA", "GB" => "UK", var x => x };

    // A provider writes the call sign in brackets: "abc 7 (WZVN) Fort Myers".
    private static IEnumerable<string> ChannelCallSigns(string name) =>
        BracketSign().Matches(name).Select(m => m.Groups[1].Value).Where(x => !NotCallSigns.Contains(x)).Distinct();
    private static IEnumerable<string> StationCallSigns(Station station) =>
        LeadingSign().Matches(station.Key.ToUpperInvariant()).Concat(LeadingSign().Matches(station.Name)).Concat(BracketSign().Matches(station.Name))
            .Select(m => m.Groups[1].Value).Where(x => !NotCallSigns.Contains(x)).Distinct();

    [GeneratedRegex(@"^\s*(USA?|CAN?|UK|GB)\s*[:|\-]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Prefix();
    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]", RegexOptions.CultureInvariant)] private static partial Regex Brackets();
    [GeneratedRegex(@"H26[45]|\p{L}+|\p{Nd}+(?:P|I|K|FPS)?(?!\p{L})|\p{Nd}+", RegexOptions.CultureInvariant)] private static partial Regex Part();
    [GeneratedRegex(@"\.(us|ca|uk|gb)\d?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex KeySuffix();
    [GeneratedRegex(@"\(([KWC][A-Z]{3})(?:-?(?:TV|DT|CD|LD)\d*)?\)", RegexOptions.CultureInvariant)] private static partial Regex BracketSign();
    [GeneratedRegex(@"^([KWC][A-Z]{3})(?:-?(?:TV|DT|CD|LD)1?)?(?![A-Z0-9-])", RegexOptions.CultureInvariant)] private static partial Regex LeadingSign();
    [GeneratedRegex(@"^\s*\d{1,5}(?:\.\d{1,3})?\s*$", RegexOptions.CultureInvariant)] private static partial Regex NumberOnly();
}
