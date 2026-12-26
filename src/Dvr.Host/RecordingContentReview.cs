namespace Dvr.Host;

internal static class RecordingContentReview
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/recordings/{id}/content-review/feed", (string id,DvrStore store) => store.Db.Read(() =>
        {
            if (!Held(store,id)) return Results.NotFound();
            if (SoleContributor(store,id) is not string feed) return Results.Ok(new { channel=(object?)null });
            var channel=store.Db.Query("""
                SELECT c.id,c.name,c.guide_key,c.suggested_guide_key,c.guide_override_state,c.enabled,c.version,
                       EXISTS(SELECT 1 FROM guide_mapping_conflicts v WHERE v.channel_id=c.id) AS guide_conflict
                FROM channels c JOIN sources s ON s.id=c.source_id AND s.enabled=1 AND s.catalog_generation=c.last_seen_generation
                WHERE c.id=? AND c.catalog_state='active'
                """,feed).SingleOrDefault();
            return Results.Ok(new { channel });
        }));
        api.MapPost("/recordings/{id}/content-review/{decision}", (string id, string decision, DvrStore store, HttpContext context) =>
        {
            if (decision is not ("wrong-programme" or "reviewed-ok")) return Results.BadRequest();
            var affected = store.Db.Execute("""
                INSERT INTO recording_content_reviews(recording_id,reason)
                SELECT r.id,? FROM recordings r WHERE r.id=? AND r.deletion_state='none' AND r.has_media=1
                  AND (r.status IN ('partial','complete') OR (r.status IN ('growing','finalizing') AND
                    EXISTS(SELECT 1 FROM recording_segments s WHERE s.recording_id=r.id AND s.byte_length>0 AND s.duration_seconds>0)))
                ON CONFLICT(recording_id) DO UPDATE SET reason=excluded.reason
                """, decision, id);
            if (affected==0) return Results.Conflict();
            if (decision=="wrong-programme") context.RequestServices.GetService<PlexRecordingTuner>()?.Hold(id);
            return Results.Ok(new { reason = decision });
        });
    }

    internal static string? SoleContributor(DvrStore store,string id)
    {
        // Only sealed footage counts. Older builds retained some direct epoch observations.
        // Before any fallback, the booked physical feed also proves a legacy epoch's input.
        var contributors=store.Db.Query("""
            SELECT DISTINCT COALESCE(e.capture_channel_id,h.channel_id,CASE
              WHEN e.reason IN ('producer-start','live-buffer','provider-redirect','reconnect','refresh-delivery')
                AND NOT EXISTS(SELECT 1 FROM recording_epochs f WHERE f.recording_id=s.recording_id
                  AND f.epoch<=s.epoch AND f.reason='feed-fallback') THEN j.channel_id END) AS feed_id
            FROM (SELECT DISTINCT recording_id,epoch FROM recording_segments
                  WHERE recording_id=? AND byte_length>0 AND duration_seconds>0) s
            JOIN recordings r ON r.id=s.recording_id AND r.deletion_state='none'
            JOIN jobs j ON j.id=r.job_id AND j.recording_id=r.id
            LEFT JOIN recording_epochs e ON e.recording_id=s.recording_id AND e.epoch=s.epoch
            LEFT JOIN feed_capture_samples h ON h.recording_id=s.recording_id AND h.epoch=s.epoch
            LIMIT 2
            """,id);
        return contributors.Count==1 ? contributors[0]["feed_id"] as string : null;
    }

    internal static bool Held(DvrStore store,string id) =>
        store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM recording_content_reviews WHERE recording_id=? AND reason IN ('known-provider-slate','wrong-programme'))",id)!=0;

    internal static bool HoldExport(DvrStore store, string id, CancellationToken ct)
    {
        var existing = store.Db.Scalar<string>("SELECT reason FROM recording_content_reviews WHERE recording_id=?", id);
        if (existing != null) return existing != "reviewed-ok";
        // New captures recognize the card at ingest. Check legacy library items before their first export.
        var segments = store.Db.Query("""
            SELECT relative_path,file_volume,file_id,byte_length FROM recording_segments
            WHERE recording_id=? ORDER BY epoch,ordinal LIMIT 301
            """, id);
        if (segments.Count is 0 or > 300) return false;
        var prefix = ".working/" + id + "/";
        var buffer = new byte[128 * 1024];
        foreach (var segment in segments)
        {
            ct.ThrowIfCancellationRequested();
            if (segment["relative_path"] is not string relative || !relative.StartsWith(prefix, StringComparison.Ordinal) ||
                relative.Contains("..") || relative.Contains('\\') || relative.Contains(':') ||
                segment["file_volume"] is not string volume || segment["file_id"] is not string fileId ||
                segment["byte_length"] is not long length || length <= 0) return false;
            var path = Path.GetFullPath(Path.Combine(store.MediaRoot, relative));
            if (!File.Exists(path)) return false;
            using var file = OwnedFileDeletion.OpenVerifiedRead(path, new(volume,fileId), length);
            var sample = buffer.AsSpan(0, (int)Math.Min(length, buffer.Length));
            file.ReadExactly(sample);
            if (!new KnownProviderSlate().Observe(sample)) return false;
        }
        store.Db.Execute("INSERT OR IGNORE INTO recording_content_reviews(recording_id,reason) VALUES(?,?)", id, KnownProviderSlate.Code);
        return store.Db.Scalar<string>("SELECT reason FROM recording_content_reviews WHERE recording_id=?", id) != "reviewed-ok";
    }
}
