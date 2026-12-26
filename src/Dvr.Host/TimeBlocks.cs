namespace Dvr.Host;

internal sealed record TimeBlockRequest(long StartUtcMs);

// Channels without TV listings are shown as fixed two-hour blocks so they can still be booked.
// Blocks are only worked out for display until the owner books one; from then on they are real
// guide entries for that channel, renewed on each guide update until proper listings arrive.
internal static class TimeBlocks
{
    internal static readonly TimeSpan Ahead = TimeSpan.FromDays(7);
    private const int Hours = 2;
    private const string KeyPrefix = "dvr-blocks-";
    private static TimeZoneInfo Home => HomeTime.Zone;

    internal sealed record Block(long StartMs, long EndMs);

    // Blocks start on even hours by the clock on the wall, whatever daylight saving does.
    internal static IReadOnlyList<Block> Between(long fromMs, long toMs)
    {
        if (toMs <= fromMs) return [];
        var day = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(fromMs), Home).Date.AddDays(-1);
        var starts = new List<long>();
        for (var at = day; starts.Count == 0 || starts[^1] < toMs; at = at.AddHours(Hours))
            if (!Home.IsInvalidTime(at)) starts.Add(new DateTimeOffset(at, Home.GetUtcOffset(at)).ToUnixTimeMilliseconds());
        return starts.Zip(starts.Skip(1), (start, end) => new Block(start, end)).Where(b => b.EndMs > fromMs && b.StartMs < toMs).ToArray();
    }

    internal static string Title(string channelName) => GuideMatch.DisplayName(channelName) + " – time block";
    internal static string DisplayId(string channelId, long startMs) => $"block_{channelId}_{startMs}";

    // Which listing a blocks channel uses during a guide update. A booking keeps the blocks it was made from.
    internal static Dictionary<string, (string Key, bool Booked)> Assigned(NativeSqlite db, string sourceId) =>
        db.Query("SELECT b.channel_id,b.guide_key,(" + BookedSql + ") AS booked FROM guide_blocks b WHERE b.source_id=?", sourceId)
            .Where(r => (long)r["booked"]! == 1 || ((string)r["guide_key"]!).StartsWith(KeyPrefix, StringComparison.Ordinal))
            .ToDictionary(r => (string)r["channel_id"]!, r => ((string)r["guide_key"]!, (long)r["booked"]! == 1), StringComparer.Ordinal);

    private const string BookedSql = """
        SELECT EXISTS(SELECT 1 FROM jobs j JOIN programmes p ON p.id=j.programme_id JOIN guide_airings a ON a.id=p.airing_id
          JOIN source_guides g ON g.id=a.guide_id WHERE j.state IN ('scheduled','recording')
          AND g.source_id=b.source_id AND g.guide_key=b.guide_key AND a.title=b.title)
        """;

    // Changes whenever a block is opened, booked or cancelled.
    internal static string State(NativeSqlite db, string sourceId) => db.Scalar<string>("""
        SELECT COALESCE(GROUP_CONCAT(b.channel_id||'|'||b.guide_key||'|'||b.title||'|'||COALESCE((
          SELECT GROUP_CONCAT(j.id||j.state||p.start_ms) FROM jobs j JOIN programmes p ON p.id=j.programme_id
          WHERE j.channel_id=b.channel_id AND j.state IN ('scheduled','recording')),''),char(10)),'')
        FROM (SELECT * FROM guide_blocks WHERE source_id=? ORDER BY channel_id) b
        """, sourceId)!;

    // Adds the blocks to a freshly read guide. The caller holds the source lock.
    internal static CatalogImporter.GuideItem[] AddTo(NativeSqlite db, string sourceId, FeedIdentity.Plan plan, CatalogImporter.GuideItem[] guide, long now)
    {
        var rows = db.Query("SELECT channel_id,guide_key,title FROM guide_blocks WHERE source_id=?", sourceId);
        if (rows.Count == 0) return guide;
        var keys = plan.Feeds.Where(f => !string.IsNullOrEmpty(f.GuideKey)).ToDictionary(f => f.Id, f => f.GuideKey!, StringComparer.Ordinal);
        var listed = guide.Select(g => g.Channel).ToHashSet(StringComparer.Ordinal);
        var extra = new List<CatalogImporter.GuideItem>();
        foreach (var row in rows)
        {
            var key = (string)row["guide_key"]!; var title = (string)row["title"]!;
            if (!keys.TryGetValue((string)row["channel_id"]!, out var current) || current != key) continue;
            var blocks = listed.Contains(key) ? Booked(db, sourceId, key, title) : Between(now, now + (long)Ahead.TotalMilliseconds);
            extra.AddRange(blocks.Select(b => new CatalogImporter.GuideItem(key, title,
                DateTimeOffset.FromUnixTimeMilliseconds(b.StartMs), DateTimeOffset.FromUnixTimeMilliseconds(b.EndMs), null, "other")));
        }
        return extra.Count == 0 ? guide : [.. guide, .. extra.DistinctBy(x => (x.Channel, x.Start))];
    }

    // Once proper listings are in and no booking needs them, the blocks are finished with.
    internal static void Retire(NativeSqlite db, string sourceId, long now) => db.Execute($"""
        DELETE FROM guide_blocks WHERE rowid IN (SELECT b.rowid FROM guide_blocks b JOIN channels c ON c.id=b.channel_id
          WHERE b.source_id=? AND NOT ({BookedSql}) AND (c.guide_key IS NOT b.guide_key OR EXISTS(
            SELECT 1 FROM source_guides g JOIN guide_airings a ON a.guide_id=g.id
            WHERE g.source_id=b.source_id AND g.guide_key=b.guide_key AND a.current=1 AND a.end_ms>? AND a.title<>b.title)))
        """, sourceId, now);

    private static IReadOnlyList<Block> Booked(NativeSqlite db, string sourceId, string key, string title) => db.Query("""
        SELECT DISTINCT a.start_ms,a.end_ms FROM jobs j JOIN programmes p ON p.id=j.programme_id JOIN guide_airings a ON a.id=p.airing_id
        JOIN source_guides g ON g.id=a.guide_id WHERE j.state IN ('scheduled','recording') AND g.source_id=? AND g.guide_key=? AND a.title=?
        """, sourceId, key, title).Select(r => new Block((long)r["start_ms"]!, (long)r["end_ms"]!)).ToArray();

    // Turns a displayed block into a guide entry that can be booked, and returns its ID.
    internal static async Task<string> OpenAsync(DvrStore store, string channelId, long startMs, CancellationToken ct)
    {
        var sourceId = store.Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?", channelId) ?? throw new FindException(404, "channel-not-found");
        // Doesn't wait for a guide that is coming in: the update looks at the blocks once more before it saves.
        using var gate = await store.LockStreamsAsync(sourceId, ct);
        return store.Db.Transaction(() =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var channel = store.Db.Query("""
                SELECT c.name,c.guide_key,s.catalog_generation,s.last_import_ms FROM guide_eligible_channels c JOIN sources s ON s.id=c.source_id
                WHERE c.id=? AND s.enabled=1 AND c.enabled=1 AND c.catalog_state='active' AND c.guide_override_state='provider'
                  AND c.last_seen_generation=s.catalog_generation
                """, channelId).SingleOrDefault() ?? throw new FindException(409, "live-station-unavailable");
            var blocks = Between(now, now + (long)Ahead.TotalMilliseconds);
            var wanted = blocks.FirstOrDefault(b => b.StartMs == startMs) ?? throw new FindException(422, "time-block-invalid");
            var key = channel["guide_key"] is string { Length: > 0 } existing ? existing : KeyPrefix + channelId;
            var title = store.Db.Scalar<string>("SELECT title FROM guide_blocks WHERE source_id=? AND guide_key=? LIMIT 1", sourceId, key) ?? Title((string)channel["name"]!);
            if (store.Db.Scalar<long>("""
                SELECT EXISTS(SELECT 1 FROM source_guides g JOIN guide_airings a ON a.guide_id=g.id
                  WHERE g.source_id=? AND g.guide_key=? AND a.current=1 AND a.end_ms>? AND a.title<>?)
                """, sourceId, key, now, title) == 1) throw new FindException(409, "channel-has-listings");
            store.Db.Execute("INSERT INTO guide_blocks(channel_id,source_id,guide_key,title,created_ms) VALUES(?,?,?,?,?) ON CONFLICT(channel_id) DO UPDATE SET guide_key=excluded.guide_key,title=excluded.title",
                channelId, sourceId, key, title, now);
            var generation = (long)channel["catalog_generation"]!;
            if (channel["guide_key"] as string != key) GuideMatch.Assign(store.Db, sourceId, channelId, key, ct);
            store.Db.Execute("""
                INSERT INTO source_guides(id,source_id,guide_key,generation,last_success_ms,anchor_channel_id) VALUES(?,?,?,?,?,?)
                ON CONFLICT(source_id,guide_key) DO UPDATE SET generation=excluded.generation,last_success_ms=excluded.last_success_ms,anchor_channel_id=COALESCE(anchor_channel_id,excluded.anchor_channel_id)
                """, Guid.NewGuid().ToString("N"), sourceId, key, generation, channel["last_import_ms"] ?? 0L, channelId);
            var guideId = store.Db.Scalar<string>("SELECT id FROM source_guides WHERE source_id=? AND guide_key=?", sourceId, key)!;
            foreach (var airing in GuideCatalog.Stage(blocks.Select(b => new CatalogImporter.GuideItem(key, title,
                DateTimeOffset.FromUnixTimeMilliseconds(b.StartMs), DateTimeOffset.FromUnixTimeMilliseconds(b.EndMs), null, "other")), ct))
                store.Db.Execute("""
                    INSERT INTO guide_airings(id,guide_id,title,start_ms,end_ms,identity,category,metadata_fingerprint,generation,current) VALUES(?,?,?,?,?,?,?,?,?,1)
                    ON CONFLICT(guide_id,start_ms,end_ms,metadata_fingerprint) DO UPDATE SET generation=excluded.generation,current=1
                    """, Guid.NewGuid().ToString("N"), guideId, airing.Title, airing.Start, airing.End, airing.Identity, airing.Category, airing.Fingerprint, generation);
            return store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE guide_id=? AND start_ms=? AND end_ms=? AND title=? AND current=1", guideId, wanted.StartMs, wanted.EndMs, title)!;
        });
    }
}
