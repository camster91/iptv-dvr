using Dvr.Core;

namespace Dvr.Host;

internal sealed class RetentionService(DvrStore store, ILogger<RetentionService> logger) : BackgroundService
{
    private readonly object deletionLock = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Sweep(DateTimeOffset.UtcNow); }
            catch (Exception ex) { logger.LogError("Retention sweep failed {Code}", ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); } catch (OperationCanceledException) { }
        }
    }

    internal void Sweep(DateTimeOffset now)
    {
        using var admission = store.Activity.TryEnter(out _);
        if (admission is null) return;
        // Destructive retention remains fail-closed until handle-relative deletion and
        // independent race testing approve this gate. Policy configuration alone never enables it.
        if (store.Db.Scalar<long>("SELECT retention_enabled FROM settings WHERE id=1") != 1) return;
        var cutoff = (now - RetentionPolicy.Age).ToUnixTimeMilliseconds();
        foreach (var row in store.Db.Query($"""
            SELECT r.* FROM recordings r
            WHERE r.status IN ('complete','partial') AND r.finished_ms IS NOT NULL AND r.finished_ms<=?
              AND r.keep_flag=0 AND r.deletion_state IN ('none','failed','pending')
              AND (r.published_path IS NOT NULL OR EXISTS(SELECT 1 FROM recording_segments s WHERE s.recording_id=r.id) OR EXISTS(SELECT 1 FROM finalization_outputs f WHERE f.recording_id=r.id AND f.state<>'deleted'))
              AND NOT EXISTS(SELECT 1 FROM jobs j WHERE j.recording_id=r.id AND j.state IN ('recording','scheduled','finalizing'))
              AND NOT EXISTS(SELECT 1 FROM ingest_leases l JOIN jobs j ON j.id=l.job_id WHERE j.recording_id=r.id AND l.state IN ('active','draining','quarantine','lost'))
              AND NOT EXISTS(SELECT 1 FROM segment_archives a WHERE a.recording_id=r.id AND a.state IN ('copying','staged'))
              AND {PlaybackLeaseService.RetentionGuard("r.id")}
            """, cutoff, now.ToUnixTimeMilliseconds()))
        {
            lock (deletionLock) Delete(row, false);
        }
    }

    // keepWins: a recording marked Keep is refused, checked in the same step that claims the delete.
    internal IResult Remove(string id, bool keepWins = false)
    {
        using var admission = store.Activity.TryEnter(out var refusal);
        if (admission is null)
            return Results.Json(new { code = refusal!.Code }, statusCode: refusal.Status);
        lock (deletionLock)
        {
            var row = store.Db.Query("SELECT * FROM recordings WHERE id=? COLLATE BINARY", id).SingleOrDefault();
            if (row is null) return Results.NotFound();
            if (row["deletion_state"] is "deleted") return Results.NoContent();
            if (row["status"] is not ("complete" or "partial" or "failed" or "cancelled" or "missed" or "interrupted"))
                return Results.Conflict(new { code = "recording-removal-busy" });
            return Delete(row, !keepWins)
                ? Results.NoContent()
                : Results.Conflict(new { code = "recording-removal-unavailable" });
        }
    }

    private bool Delete(IReadOnlyDictionary<string, object?> row, bool manual)
    {
        var id = (string)row["id"]!; var relative = row["published_path"] as string;
        var claimed = store.Db.Transaction(() => store.Db.Execute($"""
            UPDATE recordings SET version=version+CASE WHEN deletion_state='pending' THEN 0 ELSE 1 END,deletion_state='pending'
            WHERE id=? AND deletion_state IN ('none','failed','pending') AND (?=1 OR keep_flag=0)
              AND NOT EXISTS(SELECT 1 FROM commercial_exports e WHERE e.recording_id=recordings.id AND e.state='writing')
              AND NOT EXISTS(SELECT 1 FROM jobs j WHERE j.recording_id=recordings.id AND j.state IN ('recording','scheduled','finalizing'))
              AND NOT EXISTS(SELECT 1 FROM ingest_leases l JOIN jobs j ON j.id=l.job_id WHERE j.recording_id=recordings.id AND l.state IN ('active','draining','quarantine','lost'))
              AND NOT EXISTS(SELECT 1 FROM segment_archives a WHERE a.recording_id=recordings.id AND a.state IN ('copying','staged'))
              AND {PlaybackLeaseService.RetentionGuard("recordings.id")}
            """, id, manual, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (claimed != 1) return false;
        try
        {
            var rootIdentity = store.Db.Query("SELECT root_volume,root_file_id FROM settings WHERE id=1").Single();
            if (rootIdentity["root_volume"] is not string rootVolume || rootIdentity["root_file_id"] is not string rootFileId) throw new InvalidOperationException("storage-root-identity-missing");
            var expectedRoot = new FileIdentity(rootVolume,rootFileId);
            foreach (var cut in store.Db.Query("SELECT relative_path,file_volume,file_id FROM commercial_exports WHERE recording_id=? AND state='published'", id))
            {
                if (cut["relative_path"] is not string path || cut["file_volume"] is not string volume || cut["file_id"] is not string fileId)
                    throw new InvalidOperationException("commercial-file-identity-missing");
                if (File.Exists(Path.Combine(store.MediaRoot,path)))
                    OwnedFileDeletion.Delete(store.MediaRoot,expectedRoot,path,new FileIdentity(volume,fileId));
            }
            SegmentArchive.DeleteRetained(store, id);
            var spool = CaptureSpool.Find(store,id);
            var segmentRoot = spool == null ? store.MediaRoot : CaptureSpool.Verify(spool);
            var segmentRootId = spool == null ? expectedRoot : new FileIdentity((string)spool["volume"]!, (string)spool["file_id"]!);
            foreach(var segment in store.Db.Query("SELECT relative_path,file_volume,file_id FROM recording_segments WHERE recording_id=?",id))
            {
                if(segment["file_volume"] is string volume && segment["file_id"] is string fileId && File.Exists(Path.Combine(segmentRoot,((string)segment["relative_path"]!).Replace('/',Path.DirectorySeparatorChar))))
                    OwnedFileDeletion.Delete(segmentRoot,segmentRootId,(string)segment["relative_path"]!,new FileIdentity(volume,fileId));
            }
            foreach(var output in store.Db.Query("SELECT staging_relative_path,final_relative_path,state,file_volume,file_id FROM finalization_outputs WHERE recording_id=? AND state<>'deleted'",id))
            {
                if(output["file_volume"] is not string volume||output["file_id"] is not string fileId)throw new InvalidOperationException("finalization-output-identity-missing");
                var relativeOutput=(string)output["staging_relative_path"]!;if(((string)output["state"]! is "publishing" or "published")&&output["final_relative_path"] is string finalCandidate&&File.Exists(Path.Combine(store.MediaRoot,finalCandidate.Replace('/',Path.DirectorySeparatorChar))))relativeOutput=finalCandidate;
                var full=Path.Combine(store.MediaRoot,relativeOutput.Replace('/',Path.DirectorySeparatorChar));if(File.Exists(full))OwnedFileDeletion.Delete(store.MediaRoot,expectedRoot,relativeOutput,new FileIdentity(volume,fileId));store.Db.Execute("UPDATE finalization_outputs SET state='deleted',updated_ms=? WHERE recording_id=?",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),id);
            }
            if(relative is not null)
            {
                if(row["published_volume"] is not string publishedVolume||row["published_file_id"] is not string publishedFileId)throw new InvalidOperationException("published-file-identity-missing");
                var publishedFull=Path.Combine(store.MediaRoot,relative.Replace('/',Path.DirectorySeparatorChar));if(File.Exists(publishedFull))OwnedFileDeletion.Delete(store.MediaRoot,expectedRoot,relative,new FileIdentity(publishedVolume,publishedFileId));
            }
            store.Db.Execute("UPDATE recordings SET deletion_state='deleted',published_path=NULL,has_media=0,version=version+1 WHERE id=? AND deletion_state='pending'", id);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Retention blocked for recording {RecordingId} {Code}", id, ex.GetType().Name);
            store.Db.Execute("UPDATE recordings SET deletion_state='failed',version=version+1 WHERE id=?", id);
            return false;
        }
    }

}
