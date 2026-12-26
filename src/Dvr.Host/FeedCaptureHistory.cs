namespace Dvr.Host;

internal sealed record BackupFeed(string Id,string Name,long Recordings,double PlayableSeconds,long SourceErrors,bool Preferred);

internal static class FeedCaptureHistory
{
    internal const int MaximumBackups = 4;

    internal static void Initialize(DvrStore store) => store.Db.Execute("""
        CREATE TABLE IF NOT EXISTS feed_capture_samples(
          recording_id TEXT NOT NULL, epoch INTEGER NOT NULL, channel_id TEXT NOT NULL,
          observed_ms INTEGER NOT NULL, playable_seconds REAL NOT NULL,
          source_error TEXT, PRIMARY KEY(recording_id,epoch));
        CREATE INDEX IF NOT EXISTS feed_capture_recent ON feed_capture_samples(channel_id,observed_ms DESC);
        """);

    internal static void Observe(DvrStore store, string channelId,string recordingId,int epoch,
        string result,int? status,TimeSpan? retryAfter,string? damage = null)
    {
        // Redirects, local disk/worker faults, provider-wide auth/quota throttles
        // and cancellation are not evidence about a particular physical feed.
        var sourceError = retryAfter is null && (result is "known-provider-slate" or "source-empty" or "source-closed" or "source-stalled" or RecorderService.FeedBuffering or RecorderService.FeedUnplayable or PictureWatch.Frozen or PictureWatch.Silent
            or "source-header-timeout" or "source-precheck-timeout" or "source-connection-failed"
            or "source-transient-http" or "direct-mpegts-required" or "direct-mpegts-signature-required"
            || result == "source-http-rejected" && status is 404 or 410);
        if (!sourceError && result != "scheduled-end") return;
        store.Db.Transaction(() =>
        {
            var seconds = store.Db.Scalar<double>("""
                SELECT COALESCE(SUM(duration_seconds),0.0) FROM recording_segments
                WHERE recording_id=? AND epoch=? AND duration_seconds>0 AND byte_length>0
                """,recordingId,epoch);
            if (!sourceError && seconds<=0) return false;
            if (Unreachable(result) && seconds<=0 && ProviderDown(store,channelId)) return false;
            store.Db.Execute("""
                INSERT OR IGNORE INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error)
                VALUES(?,?,?,?,?,?)
                """,recordingId,epoch,channelId,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),seconds,sourceError ? result : damage);
            store.Db.Execute("""
                DELETE FROM feed_capture_samples WHERE channel_id=? AND rowid NOT IN
                (SELECT rowid FROM feed_capture_samples WHERE channel_id=? ORDER BY observed_ms DESC,rowid DESC LIMIT 128)
                """,channelId,channelId);
            return true;
        });
    }


    private static bool Unreachable(string? code) => code is "source-connection-failed" or "source-precheck-timeout" or "source-header-timeout" or "source-transient-http";

    // Two stations out of reach within three minutes, while nothing else comes in from that provider, is the provider
    // and not the copy that happened to be tried. The marks the outage already left are taken back.
    private static bool ProviderDown(DvrStore store,string channelId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        const string Lately = """
            channel_id IN (SELECT o.id FROM channels o JOIN channels c ON c.source_id=o.source_id WHERE c.id=?) AND observed_ms>? AND playable_seconds<=0
              AND source_error IN ('source-connection-failed','source-precheck-timeout','source-header-timeout','source-transient-http')
            """;
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM feed_capture_samples h JOIN channels o ON o.id=h.channel_id JOIN channels c ON c.id=? WHERE o.guide_key IS NOT c.guide_key AND " + Lately + ")", channelId, channelId, now - 180_000) == 0) return false;
        if (store.Db.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM recordings r JOIN recording_segments s ON s.recording_id=r.id JOIN recording_epochs e ON e.recording_id=s.recording_id AND e.epoch=s.epoch
              JOIN channels o ON o.id=e.capture_channel_id JOIN channels c ON c.source_id=o.source_id WHERE r.status='growing' AND c.id=? AND s.sealed_ms>?)
            """, channelId, now - 20_000) == 1) return false;
        store.Db.Execute("DELETE FROM feed_capture_samples WHERE " + Lately, channelId, now - 180_000);
        return true;
    }

    // Everything that chooses or shows a copy uses this per-recording score, for the channels named in "station".
    // Every drop costs as much as five minutes of video, so a copy that is always there again within a second still
    // loses to one that stays up. A feed without samples is neutral. Takes two times: a week ago and 30 days ago.
    internal const string History = """
            , runs AS (
                SELECT h.channel_id,SUM(h.playable_seconds) AS seconds,
                   CASE WHEN v.recording_id IS NULL THEN MIN(1.0,SUM(h.playable_seconds)/60.0)*
                     COALESCE(SUM(h.playable_seconds)/NULLIF(SUM(h.playable_seconds)+300.0*COUNT(h.source_error),0),0.0) ELSE 0.0 END AS success,
                   COUNT(h.source_error) AS errors,MAX(h.observed_ms) AS last_ms,
                   CASE WHEN MAX(h.observed_ms)>=? THEN 2.0 ELSE 1.0 END AS weight
                FROM station c JOIN feed_capture_samples h ON h.channel_id=c.id
                LEFT JOIN recording_content_reviews v ON v.recording_id=h.recording_id AND v.reason IN ('wrong-programme','known-provider-slate')
                WHERE h.observed_ms>=?
                GROUP BY h.channel_id,h.recording_id
            ), history AS (
                SELECT channel_id,COUNT(*) AS samples,SUM(seconds) AS seconds,SUM(errors) AS errors,MAX(last_ms) AS last_ms,
                  (1.0+SUM(weight*success))/(2.0+SUM(weight)) AS score
                FROM runs GROUP BY channel_id
            )
            """;

    // Copies that let us down go last, then those that keep dropping, then the best picture, then the best record.
    internal const string Best = FeedQuality.Trouble + "," + FeedQuality.Tier + " DESC,COALESCE(h.score,0.5) DESC";

    internal static IReadOnlyDictionary<string,object?>? Primary(DvrStore store,string airingId,string? existingFeed = null)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = store.Db.Query("""
            WITH station AS (
                SELECT c.id,c.source_id,c.name,c.guide_key,a.end_ms,anchor.name AS anchor_name,
                  (c.id IS pref.channel_id) AS pinned,(c.id=g.anchor_channel_id) AS anchor_feed
                FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN sources s ON s.id=g.source_id
                JOIN guide_eligible_channels anchor ON anchor.id=g.anchor_channel_id AND anchor.source_id=s.id
                  AND anchor.catalog_state='active' AND anchor.last_seen_generation=s.catalog_generation
                  AND anchor.guide_key=g.guide_key AND anchor.suggested_guide_key=g.guide_key
                JOIN guide_eligible_channels c ON c.source_id=s.id AND c.guide_key=g.guide_key
                LEFT JOIN guide_feed_preferences pref ON pref.guide_id=g.id
                WHERE a.id=? AND a.current=1 AND s.enabled=1 AND a.generation=s.catalog_generation
                  AND g.generation=s.catalog_generation AND c.enabled=1 AND c.catalog_state='active'
                  AND c.last_seen_generation=s.catalog_generation AND c.guide_override_state<>'cleared'
                  AND c.suggested_guide_key=g.guide_key AND (? IS NULL OR c.id=?)
            )
            """ + History + """
            SELECT c.* FROM station c LEFT JOIN history h ON h.channel_id=c.id
            """ + FeedQuality.Join + " ORDER BY c.pinned DESC," + Best + """
            ,c.anchor_feed DESC,c.id
            """,airingId,existingFeed,existingFeed,now.AddDays(-7).ToUnixTimeMilliseconds(),now.AddDays(-30).ToUnixTimeMilliseconds());
        return rows.FirstOrDefault(row => GuideCollisionGuard.SameStation((string)row["guide_key"]!,
            (string)row["name"]!, (string)row["anchor_name"]!));
    }

    // booked: the entry comes from CurrentAiring, which also allows one that has dropped out of the guide.
    internal static IReadOnlyList<BackupFeed> Candidates(DvrStore store,string airingId,string primaryId,bool booked=false) =>
        store.Db.Transaction(() =>
    {
        var now = DateTimeOffset.UtcNow;
        // Recent evidence gets double weight. A source without history starts in the middle at 0.5.
        var rows = store.Db.Query("""
            WITH station AS (
                SELECT c.id,c.name,c.stream_ref,c.enabled,c.guide_override_state,c.guide_key,c.suggested_guide_key,g.id AS guide_id
                FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id
                JOIN sources s ON s.id=g.source_id
                JOIN guide_eligible_channels c ON c.source_id=s.id AND c.guide_key=g.guide_key
                WHERE a.id=? AND s.enabled=1 AND (? OR a.current=1 AND a.generation=s.catalog_generation
                  AND g.generation=s.catalog_generation) AND c.last_seen_generation=s.catalog_generation
                  AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
            )
            """ + History + """

            SELECT c.id,c.name,c.guide_key,p.name AS primary_name,c.guide_override_state AS override_state,
              (c.enabled=1 AND c.stream_ref<>p.stream_ref AND
                (c.guide_override_state IN ('provider','manual') OR c.suggested_guide_key=c.guide_key)
                AND (p.guide_override_state IN ('provider','manual') OR p.suggested_guide_key=p.guide_key)) AS eligible,
              (c.id IS pref.channel_id) AS preferred,COALESCE(h.samples,0) AS samples,
              COALESCE(h.seconds,0.0) AS seconds,COALESCE(h.errors,0) AS errors
            FROM station c JOIN station p ON p.id=? AND p.id<>c.id AND p.enabled=1
            LEFT JOIN guide_feed_preferences pref ON pref.guide_id=c.guide_id
            LEFT JOIN history h ON h.channel_id=c.id
            """ + FeedQuality.Join + " ORDER BY preferred DESC," + Best + """
            ,c.id
            """,airingId,booked,now.AddDays(-7).ToUnixTimeMilliseconds(),now.AddDays(-30).ToUnixTimeMilliseconds(),primaryId);
        // A feed the owner explicitly assigned to this guide station is trusted as that
        // station even when its provider label differs. Any other feed whose label names another
        // station is left out; the ones that do match stay usable.
        return rows.Where(row=>(long)row["eligible"]! == 1 && ((string)row["override_state"]! == "manual" ||
                GuideCollisionGuard.SameStation((string)row["guide_key"]!, (string)row["primary_name"]!, (string)row["name"]!))).Take(MaximumBackups).Select(row=>new BackupFeed(
            (string)row["id"]!, (string)row["name"]!, (long)row["samples"]!, Convert.ToDouble(row["seconds"]),
            (long)row["errors"]!, (long)row["preferred"]! == 1)).ToArray();
    });
}
