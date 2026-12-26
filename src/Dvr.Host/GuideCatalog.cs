using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dvr.Host;

internal static class GuideCatalog
{
    internal const string ProjectionLookupSql = "SELECT p.* FROM programmes p INDEXED BY programme_projection_window CROSS JOIN channels c WHERE c.id=p.channel_id AND c.source_id=? AND c.guide_key=? AND c.catalog_state='active' AND p.start_ms=? AND p.end_ms=? AND p.title=?";
    internal const string SmallStationProjectionSql = "SELECT p.* FROM channels c CROSS JOIN programmes p WHERE c.id=p.channel_id AND c.source_id=? AND c.guide_key=? AND c.catalog_state='active' AND p.start_ms=? AND p.end_ms=? AND p.title=?";
    internal sealed record Airing(string GuideKey, string Title, long Start, long End, string? Episode, string Identity, string Category, string Fingerprint,
        string? Subtitle = null, string? Description = null, int? SeasonNumber = null,
        int? EpisodeNumber = null, string? OriginalAirDate = null, bool? IsNew = null, bool? IsRepeat = null);

    internal static Airing[] Stage(IEnumerable<CatalogImporter.GuideItem> items, CancellationToken ct)
    {
        var unique = new Dictionary<(string, long, long, string), Airing>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var text in new[] { item.Channel, item.Title, item.EpisodeKey, item.Category })
                if (text?.Length > 4096) throw new InvalidOperationException("guide-metadata-limit");
            var identity = item.EpisodeKey is null ? "titleOnly" : "verified";
            var fingerprint = Fingerprint(item.Title, item.EpisodeKey, identity, item.Category);
            var key = (item.Channel, item.Start.ToUnixTimeMilliseconds(), item.End.ToUnixTimeMilliseconds(), item.Title);
            var airing = new Airing(key.Item1, item.Title, key.Item2, key.Item3, item.EpisodeKey, identity, item.Category, fingerprint,
                item.Subtitle, item.Description, item.SeasonNumber, item.EpisodeNumber,
                item.OriginalAirDate, item.IsNew, item.IsRepeat);
            // A guide sometimes lists one show twice. Keep the entry that names the episode, else the first.
            if (unique.TryGetValue(key, out var old) && old.Fingerprint != fingerprint && (old.Episode is not null || airing.Episode is null)) continue;
            unique[key] = airing;
        }
        return unique.Values.ToArray();
    }

    private static string Fingerprint(string title, string? episode, string identity, string category) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new string?[] { title, episode, identity, category }))));

    // All methods that mutate canonical/projection data require the caller's transaction.
    internal static void Publish(NativeSqlite db, string sourceId, FeedIdentity.Plan plan, Airing[] airings, long now, CancellationToken ct, bool everything = false)
    {
        RequireTransaction(db);
        var unchanged = everything ? [] : Unchanged(db, sourceId, plan, airings, ct);
        SeriesEpisodeNumbers.BeforePublication(db,sourceId,plan.Generation);
        db.Execute("UPDATE guide_airings SET current=0 WHERE current<>0 AND generation<>? AND guide_id IN (SELECT id FROM source_guides WHERE source_id=?)", plan.Generation, sourceId);
        db.Execute("""
            UPDATE programmes SET projection_state='historical' WHERE projection_state IS NOT 'historical' AND channel_id IN (SELECT id FROM channels WHERE source_id=?)
              AND NOT EXISTS(SELECT 1 FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN channels c ON c.id=programmes.channel_id
                WHERE a.id=programmes.airing_id AND a.current=1 AND a.generation=? AND g.source_id=c.source_id AND g.guide_key=c.guide_key AND c.catalog_state='active')
            """, sourceId, plan.Generation);
        var feeds = plan.Feeds.Where(x => !string.IsNullOrEmpty(x.GuideKey)).GroupBy(x => x.GuideKey!, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Select(f => f.Id).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var guides = db.Query("SELECT * FROM source_guides WHERE source_id=?", sourceId)
            .ToDictionary(x => (string)x["guide_key"]!, StringComparer.Ordinal);
        var guideIds = new Dictionary<string, (string Id, string? Anchor,string ProjectionQuery)>(StringComparer.Ordinal);
        foreach (var pair in feeds)
        {
            ct.ThrowIfCancellationRequested();
            guides.TryGetValue(pair.Key, out var old);
            var id = old?["id"] as string ?? Guid.NewGuid().ToString("N");
            var anchor = old?["anchor_channel_id"] as string;
            // Keep the original station as the reference while its manual correction is unresolved.
            // The collision guard can replace it with a matching sibling after catalogue publication.
            bool detached = anchor is not null && !pair.Value.Contains(anchor) && db.Scalar<long>("""
                SELECT EXISTS(SELECT 1 FROM channels WHERE id=? AND source_id=? AND guide_override_state IN ('cleared','manual')
                  AND guide_key IS NOT ? AND suggested_guide_key=?)
                """,anchor,sourceId,pair.Key,pair.Key)==1;
            if (!detached && (anchor is null || !pair.Value.Contains(anchor)))
            {
                // Prefer an established legacy projection, never an arbitrary variant over it.
                anchor = db.Scalar<string>("SELECT p.channel_id FROM programmes p JOIN channels c ON c.id=p.channel_id WHERE c.source_id=? AND c.guide_key=? AND c.catalog_state='active' ORDER BY p.channel_id,p.id LIMIT 1", sourceId, pair.Key);
                if (anchor is null || !pair.Value.Contains(anchor)) anchor = pair.Value.OrderBy(x => x, StringComparer.Ordinal).First();
            }
            db.Execute("INSERT INTO source_guides(id,source_id,guide_key,generation,last_success_ms,anchor_channel_id) VALUES(?,?,?,?,?,?) ON CONFLICT(source_id,guide_key) DO UPDATE SET generation=excluded.generation,last_success_ms=excluded.last_success_ms,anchor_channel_id=excluded.anchor_channel_id",
                id, sourceId, pair.Key, plan.Generation, now, anchor);
            // Shared titles and broadcast times can match hundreds of unrelated stations.
            // Probe the programme's exact channel/window key when the station has few feeds.
            // Keep the window-first lookup for large station groups.
            var projectionQuery=pair.Value.Count<=32 ? SmallStationProjectionSql : ProjectionLookupSql;
            guideIds[pair.Key] = (id, detached ? null : anchor, projectionQuery);
        }
        foreach (var airing in airings)
        {
            ct.ThrowIfCancellationRequested();
            if (unchanged.Contains(airing) || !guideIds.TryGetValue(airing.GuideKey, out var guide)) continue;
            var id = db.Scalar<string>("SELECT id FROM guide_airings WHERE guide_id=? AND start_ms=? AND end_ms=? AND metadata_fingerprint=?", guide.Id, airing.Start, airing.End, airing.Fingerprint) ?? Guid.NewGuid().ToString("N");
            db.Execute("INSERT INTO guide_airings(id,guide_id,title,start_ms,end_ms,episode_key,identity,category,metadata_fingerprint,generation,current,subtitle,description,season_number,episode_number,original_air_date,is_new,is_repeat) VALUES(?,?,?,?,?,?,?,?,?,?,1,?,?,?,?,?,?,?) ON CONFLICT(guide_id,start_ms,end_ms,metadata_fingerprint) DO UPDATE SET generation=excluded.generation,current=1,subtitle=excluded.subtitle,description=excluded.description,season_number=excluded.season_number,episode_number=excluded.episode_number,original_air_date=excluded.original_air_date,is_new=excluded.is_new,is_repeat=excluded.is_repeat",
                id, guide.Id, airing.Title, airing.Start, airing.End, airing.Episode, airing.Identity, airing.Category, airing.Fingerprint, plan.Generation,
                airing.Subtitle, airing.Description, airing.SeasonNumber, airing.EpisodeNumber,
                airing.OriginalAirDate, airing.IsNew, airing.IsRepeat);
            SeriesEpisodeNumbers.Observe(db,id,airing.Description,airing.SeasonNumber,airing.EpisodeNumber,airing.Episode);
            if (guide.Anchor is null) continue;
            // Link only exact legacy metadata matches on currently resolved feeds.
            var anchorLinked = false;
            foreach (var projection in db.Query(guide.ProjectionQuery, sourceId, airing.GuideKey, airing.Start, airing.End, airing.Title))
            {
                var previousAiring = projection["airing_id"] as string;
                var exact = MetadataEquals(projection, airing) && (previousAiring is null || previousAiring == id);
                if (!exact && !Referenced(db, (string)projection["id"]!)) continue;
                if (exact) db.Execute("UPDATE programmes SET airing_id=?,projection_state='current' WHERE id=?", id, projection["id"]);
                else Repoint(db, projection, id, airing.Episode, airing.Identity, airing.Category);
                if (Equals(projection["channel_id"],guide.Anchor)) anchorLinked = true;
            }
            // The exact anchor row already has the target metadata, airing ID and state.
            // First imports, new airings and differing legacy projections use full materialization.
            if (!anchorLinked) Materialize(db, guide.Anchor, id, "anchor");
        }
        ct.ThrowIfCancellationRequested();
        db.Execute("""
            UPDATE guide_airings SET subtitle=NULL,description=NULL
            WHERE current=0 AND (subtitle IS NOT NULL OR description IS NOT NULL)
              AND guide_id IN (SELECT id FROM source_guides WHERE source_id=?)
            """,sourceId);
    }

    // Most of a guide is the same as last time. Those listings only get the new generation, which keeps the database
    // free for recordings; everything else goes the long way. A station counts as settled when every programme of its
    // channels from here on already belongs to a current listing of that same station.
    private static HashSet<Airing> Unchanged(NativeSqlite db, string sourceId, FeedIdentity.Plan plan, Airing[] airings, CancellationToken ct)
    {
        var same = new HashSet<Airing>(ReferenceEqualityComparer.Instance);
        if (airings.Length == 0 || db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.source_id=? AND a.current=1 AND a.generation>=?)", sourceId, plan.Generation) == 1) return same;
        var unsettled = db.Query("""
            SELECT DISTINCT c.guide_key FROM programmes p JOIN channels c ON c.id=p.channel_id
            LEFT JOIN guide_airings a ON a.id=p.airing_id LEFT JOIN source_guides g ON g.id=a.guide_id
            WHERE c.source_id=? AND c.catalog_state='active' AND c.guide_key IS NOT NULL AND p.end_ms>=?
              AND (p.projection_state IS NOT 'current' OR a.current IS NOT 1 OR g.source_id IS NOT c.source_id OR g.guide_key IS NOT c.guide_key)
            """, sourceId, airings.Min(x => x.End)).Select(r => (string)r["guide_key"]!).ToHashSet(StringComparer.Ordinal);
        var stations = plan.Feeds.Where(x => !string.IsNullOrEmpty(x.GuideKey)).GroupBy(x => x.GuideKey!, StringComparer.Ordinal)
            .Where(x => !unsettled.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Select(f => f.Id).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var known = new Dictionary<(string, long, long, string), IReadOnlyDictionary<string, object?>>();
        foreach (var row in db.Query("""
            SELECT a.id,g.guide_key,g.anchor_channel_id,a.start_ms,a.end_ms,a.metadata_fingerprint,a.subtitle,a.description,a.season_number,a.episode_number,a.original_air_date,a.is_new,a.is_repeat
            FROM source_guides g JOIN guide_airings a ON a.guide_id=g.id AND a.current=1 JOIN programmes p ON p.airing_id=a.id AND p.channel_id=g.anchor_channel_id
            WHERE g.source_id=? AND p.projection_state='current' AND p.title=a.title AND p.start_ms=a.start_ms AND p.end_ms=a.end_ms
              AND p.episode_key IS a.episode_key AND p.identity=a.identity AND p.category=a.category
            """, sourceId))
            if (stations.TryGetValue((string)row["guide_key"]!, out var feeds) && feeds.Contains((string)row["anchor_channel_id"]!))
                known[((string)row["guide_key"]!, (long)row["start_ms"]!, (long)row["end_ms"]!, (string)row["metadata_fingerprint"]!)] = row;
        foreach (var airing in airings)
        {
            ct.ThrowIfCancellationRequested();
            if (!known.TryGetValue((airing.GuideKey, airing.Start, airing.End, airing.Fingerprint), out var row)
                || row["subtitle"] as string != airing.Subtitle || row["description"] as string != airing.Description
                || row["season_number"] as long? != airing.SeasonNumber || row["episode_number"] as long? != airing.EpisodeNumber
                || row["original_air_date"] as string != airing.OriginalAirDate
                || row["is_new"] as long? != Flag(airing.IsNew) || row["is_repeat"] as long? != Flag(airing.IsRepeat)) continue;
            db.Execute("UPDATE guide_airings SET generation=? WHERE id=?", plan.Generation, row["id"]);
            same.Add(airing);
        }
        return same;
        static long? Flag(bool? value) => value is null ? null : value.Value ? 1 : 0;
    }

    private static bool MetadataEquals(IReadOnlyDictionary<string, object?> row, Airing airing) =>
        (row["episode_key"] as string) == airing.Episode && (row["identity"] as string) == airing.Identity && (row["category"] as string) == airing.Category;

    internal static string Materialize(NativeSqlite db, string channelId, string airingId, string origin = "selected")
    {
        RequireTransaction(db);
        var airing = db.Query("SELECT a.* FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN channels c ON c.source_id=g.source_id AND c.guide_key=g.guide_key WHERE a.id=? AND a.current=1 AND c.id=? AND c.catalog_state='active'", airingId, channelId).SingleOrDefault()
            ?? throw new InvalidOperationException("guide-airing-unavailable");
        if (origin != "anchor" && db.Scalar<long>("SELECT enabled FROM channels WHERE id=?", channelId) != 1)
            throw new InvalidOperationException("guide-airing-unavailable");
        var old = db.Query("SELECT * FROM programmes WHERE channel_id=? AND start_ms=? AND end_ms=? AND title=?", channelId, airing["start_ms"], airing["end_ms"], airing["title"]).SingleOrDefault();
        if (old is not null)
        {
            Repoint(db, old, airingId, airing["episode_key"] as string, airing["identity"] as string, airing["category"] as string);
            return (string)old["id"]!;
        }
        var id = Guid.NewGuid().ToString("N");
        db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,episode_key,identity,category,airing_id,projection_state,projection_origin) VALUES(?,?,?,?,?,?,?,?,?,'current',?)", id, channelId, airing["title"], airing["start_ms"], airing["end_ms"], airing["episode_key"], airing["identity"], airing["category"], airingId, origin);
        return id;
    }

    // The same show at the same time on the same channel, with details the provider has since changed.
    // Its booking stays; only what we know about the episode moves on.
    private static void Repoint(NativeSqlite db, IReadOnlyDictionary<string, object?> programme, string airingId, string? episode, string? identity, string? category)
    {
        var id = (string)programme["id"]!;
        var previous = programme["airing_id"] as string;
        db.Execute("UPDATE programmes SET airing_id=?,episode_key=?,identity=?,category=?,projection_state='current' WHERE id=?", airingId, episode, identity, category, id);
        // It turned out to be another episode, so the first one is still to be recorded.
        if (episode is not null) db.Execute("DELETE FROM series_episode_claims WHERE programme_id=? AND episode_key<>?", id, episode);
        if (previous is null || previous == airingId || db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs WHERE programme_id=?)", id) == 0) return;
        db.Execute("""
            INSERT INTO series_airing_numbers(airing_id,booked_number)
            SELECT ?1,COALESCE((SELECT number FROM series_airing_numbers WHERE airing_id=?1),(SELECT booked_number FROM series_airing_numbers WHERE airing_id=?2))
            WHERE true ON CONFLICT(airing_id) DO UPDATE SET booked_number=COALESCE(booked_number,excluded.booked_number)
            """, airingId, previous);
    }

    private static bool Referenced(NativeSqlite db, string id) => db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs WHERE programme_id=?) OR EXISTS(SELECT 1 FROM series_episode_claims WHERE programme_id=?)", id, id) != 0;
    private static void RequireTransaction(NativeSqlite db)
    {
        if (!db.IsInTransaction) throw new InvalidOperationException("catalog-transaction-required");
    }
}
