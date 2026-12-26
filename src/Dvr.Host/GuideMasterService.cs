namespace Dvr.Host;

internal static class GuideMasterService
{
    internal sealed record PreferenceRequest(string GuideId, long ExpectedChannelVersion, long ExpectedPreferenceVersion, bool Preferred);
    internal sealed record Option(string Id,string Name,string GuideKey);
    internal sealed record Assignment(string? GuideId, bool Preferred, bool CanPrefer, long PreferenceVersion, IReadOnlyList<Option> Options);

    // A manual guide correction changes display membership. It cannot attest that a
    // provider's shifted or otherwise differently identified feed carries this airing.
    internal static string? Preferred(DvrStore store, string guideId)
    {
        var row = store.Db.Query("""
            SELECT c.id,c.name,c.guide_key,anchor.name AS anchor_name FROM guide_feed_preferences pref
            JOIN source_guides g ON g.id=pref.guide_id
            JOIN sources s ON s.id=g.source_id JOIN guide_eligible_channels c ON c.id=pref.channel_id AND c.source_id=s.id
            JOIN guide_eligible_channels anchor ON anchor.id=g.anchor_channel_id AND anchor.guide_key=g.guide_key
              AND anchor.suggested_guide_key=g.guide_key AND anchor.catalog_state='active'
            WHERE pref.guide_id=? AND s.enabled=1 AND g.generation=s.catalog_generation
              AND c.catalog_state='active' AND c.last_seen_generation=s.catalog_generation AND c.enabled=1
              AND c.guide_key=g.guide_key AND c.suggested_guide_key=g.guide_key AND c.guide_override_state<>'cleared'
            """,guideId).SingleOrDefault();
        return row is not null && GuideCollisionGuard.SameStation((string)row["guide_key"]!, (string)row["name"]!, (string)row["anchor_name"]!)
            ? (string)row["id"]! : null;
    }

    internal static Assignment Read(DvrStore store, string channelId, string search) => store.Db.Read(() =>
    {
        if (search.Length>120) throw new FindException(422,"master-search-invalid");
        var channel = Channel(store,channelId);
        var current = channel["guide_id"] as string;
        var term = FindFold.Normalize(search);
        var options = store.Db.Query("""
            SELECT g.id,g.guide_key,COALESCE(anchor.name,g.guide_key) AS name FROM source_guides g
            JOIN sources s ON s.id=g.source_id AND s.catalog_generation=g.generation
            LEFT JOIN guide_eligible_channels anchor ON anchor.id=g.anchor_channel_id AND anchor.catalog_state='active'
            WHERE g.source_id=? AND EXISTS(SELECT 1 FROM guide_eligible_channels member WHERE member.source_id=g.source_id
                AND member.guide_key=g.guide_key AND member.catalog_state='active' AND member.last_seen_generation=g.generation)
              AND (?='' OR INSTR(dvr_fold(COALESCE(anchor.name,'')),?)>0 OR INSTR(dvr_fold(g.guide_key),?)>0)
            ORDER BY name COLLATE NOCASE,g.id LIMIT 20
            """,channel["source_id"],term,term,term).Select(row=>new Option((string)row["id"]!, (string)row["name"]!, (string)row["guide_key"]!)).ToArray();
        var version = current is null ? 0 : store.Db.Scalar<long>("SELECT COALESCE(MAX(version),0) FROM guide_feed_preferences WHERE guide_id=?",current);
        var preferred = current is not null && Preferred(store,current)==channelId;
        return new Assignment(current,preferred,Eligible(channel),version,options);
    });

    internal static object Set(DvrStore store, string channelId, PreferenceRequest request) => store.Db.Transaction(() =>
    {
        var row = Channel(store,channelId);
        if (request.GuideId != row["guide_id"] as string || row["guide_id"] is null ||
            (long)row["version"]! != request.ExpectedChannelVersion || request.ExpectedPreferenceVersion < 0)
            throw new FindException(409,"master-changed");
        if (request.Preferred && !Eligible(row)) throw new FindException(409,"master-feed-unverified");
        var saved = store.Db.Query("SELECT channel_id,version FROM guide_feed_preferences WHERE guide_id=?",request.GuideId).SingleOrDefault();
        var version = saved is null ? 0 : (long)saved["version"]!;
        if (version != request.ExpectedPreferenceVersion || !request.Preferred && saved?["channel_id"] as string != channelId)
            throw new FindException(409,"master-changed");
        store.Db.Execute("""
            INSERT INTO guide_feed_preferences(guide_id,channel_id,version) VALUES(?,?,1)
            ON CONFLICT(guide_id) DO UPDATE SET channel_id=excluded.channel_id,version=guide_feed_preferences.version+1
            """, request.GuideId, request.Preferred ? channelId : null);
        // Catalogue cursors already track channel versions. Invalidate old feed ordering.
        store.Db.Execute("UPDATE channels SET version=version+1 WHERE id=?",channelId);
        return new { preferred=request.Preferred, version=version+1 };
    });

    private static bool Eligible(IReadOnlyDictionary<string,object?> channel) =>
        (long)channel["disputed"]! == 0 && channel["guide_id"] is string && channel["guide_key"] is string key &&
        channel["suggested_guide_key"] as string == key && (long)channel["enabled"]! == 1 &&
        channel["anchor_name"] is string anchor && GuideCollisionGuard.SameStation(key,anchor,(string)channel["name"]!);

    private static IReadOnlyDictionary<string,object?> Channel(DvrStore store,string id) => store.Db.Query("""
        SELECT c.source_id,c.name,c.version,c.enabled,c.guide_key,c.suggested_guide_key,EXISTS(SELECT 1 FROM guide_mapping_conflicts q WHERE q.channel_id=c.id) AS disputed,g.id AS guide_id,anchor.name AS anchor_name FROM channels c
        JOIN sources s ON s.id=c.source_id AND s.enabled=1 AND s.catalog_generation=c.last_seen_generation
        LEFT JOIN source_guides g ON g.source_id=s.id AND g.guide_key=c.guide_key
          AND g.generation=s.catalog_generation AND c.guide_override_state<>'cleared'
        LEFT JOIN guide_eligible_channels anchor ON anchor.id=g.anchor_channel_id AND anchor.guide_key=g.guide_key
          AND anchor.suggested_guide_key=g.guide_key AND anchor.catalog_state='active'
        WHERE c.id=? AND c.catalog_state='active'
        """,id).SingleOrDefault() ?? throw new FindException(404,"master-channel-not-found");
}
