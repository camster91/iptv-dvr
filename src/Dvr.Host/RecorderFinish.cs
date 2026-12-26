using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dvr.Core;

namespace Dvr.Host;

// After the last piece: join the pieces, check the file and publish it.
internal sealed partial class RecorderService
{
    private async Task<bool> TryFinalizeDeferred(CancellationToken ct)
    {
        var idleUntil = DateTimeOffset.UtcNow + FinalizationHandoffWindow;
        if (HasUpcomingCapture(idleUntil)) return false;

        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs WHERE state='partial' AND reason IN ('adjacent-recording-segment-playback','archive-finalization-pending'))") == 0)
            return false;
        if (storage.ConfigurationIssue() is not null) return false;
        var capacity = storage.Check().AdditionalCapacityBytes;
        // Rank candidates only after checking headroom. An existing output journal
        // may need only validation/attachment, with no new full-size allocation.
        var row = store.Db.Query("""
            WITH deferred AS (
                SELECT j.id, r.id AS recording_id, r.title, r.gap_count, r.finished_ms, f.state AS output_state,
                       (SELECT COALESCE(SUM(byte_length),0) FROM recording_segments WHERE recording_id=r.id) AS size
                FROM jobs j JOIN recordings r ON r.id=j.recording_id AND r.job_id=j.id
                LEFT JOIN finalization_outputs f ON f.recording_id=r.id
                WHERE j.state='partial' AND j.reason IN ('adjacent-recording-segment-playback','archive-finalization-pending')
                    AND r.status='partial' AND r.deletion_state='none' AND r.has_media=1
            )
            SELECT * FROM deferred
            WHERE output_state IN ('intent','writing','registered','publishing','published') OR size <= ?
            ORDER BY finished_ms,id
            """, capacity).FirstOrDefault(candidate =>
            {
                try { _ = CaptureSpool.Root(store,(string)candidate["recording_id"]!); return true; }
                catch(Exception ex) when(CaptureSpool.Unavailable(ex)) { return false; }
            });
        if (row is null) return false;

        var jobId = (string)row["id"]!;
        var recordingId = (string)row["recording_id"]!;
        var leaseId = AcquireFinalizationLease(jobId, idleUntil);
        if (leaseId is null) return false;
        using var busy = Heartbeat.Long();
        try
        {
            var working = Path.Combine(CaptureSpool.Root(store, recordingId), ".working", recordingId);
            // Early termination was persisted as coverage uncertainty when assembly was deferred.
            await FinalizeRecording(jobId, recordingId, (string)row["title"]!, checked((int)(long)row["gap_count"]!),
                true, working, leaseId, ct, recoveringDeferred: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ProcessOwnershipUncertainException)
        {
            BlockForUncertainWorker(jobId, recordingId, leaseId);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Deferred recording assembly failed {Code}", RedactedCode(ex));
            if (LeaseWorkerVerifiedClosed(leaseId))
                Finish(jobId, recordingId, "partial", CaptureSpool.Find(store,recordingId) != null && CaptureSpool.Unavailable(ex) ? "archive-finalization-pending" : "deferred-finalization-failed", true, null, null);
        }

        if (LeaseWorkerVerifiedClosed(leaseId)) await ReleaseLease(leaseId, ct);
        else BlockForUncertainWorker(jobId, recordingId, leaseId);
        return true;
    }

    private async Task FinalizeRecording(string jobId, string recordingId, string title, int observedGaps, bool reachedEnd,
        string working, string leaseId, CancellationToken ct, bool recoveringDeferred = false)
    {
        if (storage.ConfigurationIssue() is not null)
        {
            if (CaptureSpool.Find(store,recordingId) != null) DeferSpoolFinalization(jobId,recordingId,!reachedEnd);
            return;
        }
        var segmentRoot = CaptureSpool.Root(store,recordingId);
        var rows = store.Db.Query("SELECT relative_path,byte_length FROM recording_segments WHERE recording_id=? ORDER BY epoch,ordinal", recordingId);
        var segments = rows.Select(x => Path.Combine(segmentRoot, ((string)x["relative_path"]!).Replace('/', Path.DirectorySeparatorChar))).Where(File.Exists).ToArray();
        var coverageUncertain = store.Db.Scalar<long>("SELECT coverage_uncertain FROM recordings WHERE id=?", recordingId) == 1;
        if (!coverageUncertain && segments.Length != rows.Count)
        {
            coverageUncertain = true;
            store.Db.Execute("UPDATE recordings SET coverage_uncertain=1,version=version+1 WHERE id=?", recordingId);
        }
        var safe = string.Concat(title.Select(c => FileNames.Forbidden.Contains(c) ? '_' : c)); if (safe.Length > 80) safe = safe[..80];var partialName=observedGaps>0||!reachedEnd||coverageUncertain;
        var stagingRelative=$".working/{recordingId}/finalization/output.mkv";var finalRelative=$"Other/{safe} - {recordingId[..8]}{(partialName?" (Partial)":"")}.mkv";var output=SafeMediaPath(stagingRelative);Directory.CreateDirectory(Path.Combine(store.MediaRoot,"Other"));
        if(await RecoverFinalizationOutput(jobId,recordingId,finalRelative,observedGaps,reachedEnd,leaseId,ct,
            requireValidatedOutput: recoveringDeferred || CaptureSpool.Find(store,recordingId) != null))return;
        if (segments.Length == 0)
        {
            var slateSeen = store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM gaps WHERE recording_id=? AND cause=?)", recordingId, KnownProviderSlate.Code) == 1;
            Finish(jobId, recordingId, "failed", slateSeen ? KnownProviderSlate.Code : "no-playable-media", false, null, null);
            return;
        }
        // The segment player already signals discontinuities. Lossless concat
        // cannot assume two provider feeds have compatible codecs or tracks.
        if (store.Db.Scalar<long>("SELECT COUNT(DISTINCT e.capture_channel_id) FROM recording_epochs e WHERE e.recording_id=? AND EXISTS(SELECT 1 FROM recording_segments s WHERE s.recording_id=e.recording_id AND s.epoch=e.epoch)", recordingId) > 1)
        {
            Finish(jobId, recordingId, "partial", "feed-fallback-segment-playback", true, null, null);
            return;
        }
        var capacity = storage.Check(rows.Sum(x => (long)x["byte_length"]!)); if (!capacity.Allowed) { Finish(jobId, recordingId, "partial", CaptureSpool.Find(store,recordingId) != null ? "archive-finalization-pending" : "finalization-" + capacity.Reason, true, null, null); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,created_ms,updated_ms) VALUES(?,?,?,'intent',?,?) ON CONFLICT(recording_id) DO UPDATE SET staging_relative_path=excluded.staging_relative_path,final_relative_path=excluded.final_relative_path,state='intent',file_volume=NULL,file_id=NULL,byte_length=NULL,updated_ms=excluded.updated_ms",recordingId,stagingRelative,finalRelative,now,now);
        using(var created=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){created.Flush(true);}var initialIdentity=OwnedFileDeletion.ReadFile(output);store.Db.Execute("UPDATE finalization_outputs SET state='writing',file_volume=?,file_id=?,byte_length=0,updated_ms=? WHERE recording_id=?",initialIdentity.Volume,initialIdentity.FileId,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId);
        var concat = Path.Combine(working, "concat.txt"); await File.WriteAllLinesAsync(concat, segments.Select(x => "file '" + x.Replace("'", "'\\''", StringComparison.Ordinal) + "'"), ct);
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true }; foreach (var arg in (string[])["-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file,pipe", "-f", "concat", "-safe", "0", "-i", concat, .. PictureAndSound, "-y", output]) start.ArgumentList.Add(arg);
        using var process = StartOwnedWorker(start,leaseId,"remux",ffmpeg);
        var diagnostics = DrainTail(process.StandardError);
        var progress = new RemuxProgress();
        var elapsed = Stopwatch.StartNew();
        var stopped = false;
        var yieldToCapture = false;
        try
        {
            while (!process.HasExited)
            {
                await Task.Delay(500,ct);
                if (process.HasExited) break;
                yieldToCapture = HasUpcomingCapture(DateTimeOffset.UtcNow.AddSeconds(30));
                if (yieldToCapture || !storage.Check().Allowed || progress.Expired(elapsed.Elapsed,new FileInfo(output).Length))
                {
                    stopped = true;
                    break;
                }
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree:true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) { } // The owned-process verification below still fences release.
                if (!await StopExactProcess(process))
                {
                    store.Db.Execute("UPDATE ingest_leases SET state='lost',worker_state='uncertain' WHERE id=?",leaseId);
                    throw new ProcessOwnershipUncertainException();
                }
            }
            MarkWorkerExited(leaseId);
            await diagnostics;
        }
        FileIdentity? stagedIdentity=null;var length=File.Exists(output)?new FileInfo(output).Length:0;if(length>0){stagedIdentity=OwnedFileDeletion.ReadFile(output);if(stagedIdentity!=initialIdentity)throw new InvalidOperationException("finalization-output-identity-changed");store.Db.Execute("UPDATE finalization_outputs SET state='registered',byte_length=?,updated_ms=? WHERE recording_id=?",length,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId);if(testCrashAfterFinalOutput)Environment.FailFast("synthetic-crash-after-final-output-registered");}
        var valid = !stopped && process.ExitCode == 0 && length > 0 && !testForceProbeFailure && await Probe(output,leaseId,ct);
        var gapEvidence = store.Db.Scalar<long>("SELECT COUNT(*) FROM gaps WHERE recording_id=?", recordingId);
        var outcome = RecordingTruth.Classify(true, valid, gapEvidence == 0 ? [] : [new Gap(DateTimeOffset.MinValue, null, GapPrecision.Unknown, "recorded")], reachedEnd && !coverageUncertain);
        if(valid){await PublishFinalizationOutput(jobId,recordingId,finalRelative,outcome.ToString().ToLowerInvariant(),ct);return;}
        store.Db.Execute("UPDATE finalization_outputs SET state='failed',updated_ms=? WHERE recording_id=?",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId);
        if (yieldToCapture)
        {
            Finish(jobId,recordingId,"partial","adjacent-recording-segment-playback",true,null,null,!reachedEnd);
            return;
        }
        logger.LogWarning("Finalization check failed {RecordingId}: stopped={Stopped} exit={Exit} bytes={Bytes} segments={Segments} elapsed={Elapsed}s ffmpeg={Ffmpeg}",
            recordingId, stopped, process.HasExited ? process.ExitCode : -1, length, rows.Count, (int)elapsed.Elapsed.TotalSeconds, diagnostics.IsCompletedSuccessfully ? diagnostics.Result : "");
        var retryArchive = CaptureSpool.Find(store,recordingId) != null && (stopped || !storage.Check().Allowed);
        Finish(jobId, recordingId, outcome.ToString().ToLowerInvariant(), retryArchive ? "archive-finalization-pending" : "finalization-validation-failed", true, null, null);
    }

    private void DeferSpoolFinalization(string jobId,string recordingId,bool uncertain)
    {
        var hasMedia = store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM recording_segments WHERE recording_id=?)",recordingId)==1;
        Finish(jobId,recordingId,hasMedia ? "partial" : "failed",hasMedia ? "archive-finalization-pending" : "no-playable-media",hasMedia,null,null,uncertain);
    }

    private async Task<bool> RecoverFinalizationOutput(string jobId, string recordingId, string finalRelative, int observedGaps,
        bool reachedEnd, string leaseId, CancellationToken ct, bool requireValidatedOutput = false)
    {
        var row=store.Db.Query("SELECT * FROM finalization_outputs WHERE recording_id=?",recordingId).SingleOrDefault();if(row is null)return false;
        var staging=SafeMediaPath((string)row["staging_relative_path"]!);var persistedFinal=row["final_relative_path"] as string??finalRelative;var final=SafeMediaPath(persistedFinal);
        var candidate=File.Exists(final)?final:File.Exists(staging)?staging:null;if(candidate is null)return false;
        if(row["file_volume"] is not string volume||row["file_id"] is not string fileId)
        {
            // The only safe unregistered recovery is the empty file created before
            // FFmpeg starts. Register its exact identity, then reclaim it normally.
            if(new FileInfo(candidate).Length!=0)throw new InvalidOperationException("finalization-output-identity-missing");
            var emptyIdentity=OwnedFileDeletion.ReadFile(candidate);volume=emptyIdentity.Volume;fileId=emptyIdentity.FileId;
            store.Db.Execute("UPDATE finalization_outputs SET state='writing',file_volume=?,file_id=?,byte_length=0,updated_ms=? WHERE recording_id=?",volume,fileId,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId);
        }
        var expected=new FileIdentity(volume,fileId);if(OwnedFileDeletion.ReadFile(candidate)!=expected)throw new InvalidOperationException("finalization-output-identity-changed");
        // A deferred remux's staging file can contain a readable but incomplete prefix.
        // Only a publication journal proves that the prior remux and validation finished.
        var validated = row["state"] is "publishing" or "published";
        if ((!requireValidatedOutput || validated) && new FileInfo(candidate).Length > 0 &&
            !testForceProbeFailure && await Probe(candidate, leaseId, ct))
        {
            if(candidate==staging){store.Db.Execute("UPDATE finalization_outputs SET state='publishing',final_relative_path=?,updated_ms=? WHERE recording_id=?",persistedFinal,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId);Directory.CreateDirectory(Path.GetDirectoryName(final)!);File.Move(staging,final,false);}
            var uncertain=store.Db.Scalar<long>("SELECT coverage_uncertain FROM recordings WHERE id=?",recordingId)==1;var gaps=store.Db.Scalar<long>("SELECT COUNT(*) FROM gaps WHERE recording_id=?",recordingId);var outcome=RecordingTruth.Classify(true,true,gaps==0?[]:[new Gap(DateTimeOffset.MinValue,null,GapPrecision.Unknown,"recorded")],reachedEnd&&!uncertain);
            AttachPublished(jobId,recordingId,persistedFinal,outcome.ToString().ToLowerInvariant(),expected,new FileInfo(final).Length);return true;
        }
        var root=store.Db.Query("SELECT root_volume,root_file_id FROM settings WHERE id=1").Single();if(root["root_volume"] is not string rv||root["root_file_id"] is not string rf)throw new InvalidOperationException("storage-root-identity-missing");OwnedFileDeletion.Delete(store.MediaRoot,new FileIdentity(rv,rf),Path.GetRelativePath(store.MediaRoot,candidate).Replace('\\','/'),expected);store.Db.Execute("UPDATE finalization_outputs SET state='reclaimed',updated_ms=? WHERE recording_id=?",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId);return false;
    }

    private async Task PublishFinalizationOutput(string jobId,string recordingId,string finalRelative,string outcome,CancellationToken ct)
    {
        var row=store.Db.Query("SELECT * FROM finalization_outputs WHERE recording_id=?",recordingId).Single();var staging=SafeMediaPath((string)row["staging_relative_path"]!);var final=SafeMediaPath(finalRelative);var expected=new FileIdentity((string)row["file_volume"]!,(string)row["file_id"]!);store.Db.Execute("UPDATE finalization_outputs SET state='publishing',final_relative_path=?,updated_ms=? WHERE recording_id=?",finalRelative,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId);Directory.CreateDirectory(Path.GetDirectoryName(final)!);File.Move(staging,final,false);if(OwnedFileDeletion.ReadFile(final)!=expected)throw new InvalidOperationException("finalization-output-identity-changed");var length=new FileInfo(final).Length;
        if(testCrashAfterJournalPublication){store.Db.Execute("UPDATE finalization_outputs SET state='published',byte_length=?,updated_ms=? WHERE recording_id=?",length,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),recordingId);store.Db.Execute("UPDATE settings SET quota_bytes=? WHERE id=1",StorageGate.MeasureUsed(store.MediaRoot));Environment.FailFast("synthetic-crash-after-journal-publication-before-attachment");}
        AttachPublished(jobId,recordingId,finalRelative,outcome,expected,length);await Task.CompletedTask;
    }

    private void AttachPublished(string jobId,string recordingId,string finalRelative,string outcome,FileIdentity identity,long length)
    {
        var finish=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();store.Db.Transaction(()=>{store.Db.Execute("UPDATE finalization_outputs SET state='published',final_relative_path=?,byte_length=?,updated_ms=? WHERE recording_id=?",finalRelative,length,finish,recordingId);store.Db.Execute("UPDATE recordings SET status=?,finished_ms=COALESCE(finished_ms,?),has_media=1,published_path=?,published_volume=?,published_file_id=?,version=version+1 WHERE id=?",outcome,finish,finalRelative,identity.Volume,identity.FileId,recordingId);store.Db.Execute("UPDATE jobs SET state=?,reason=NULL,version=version+1 WHERE id=?",outcome,jobId);});
    }

    private string SafeMediaPath(string relative){if(Path.IsPathRooted(relative)||relative.Contains("..",StringComparison.Ordinal))throw new InvalidOperationException("media-path-invalid");var root=Path.GetFullPath(store.MediaRoot).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;var path=Path.GetFullPath(Path.Combine(root,relative.Replace('/',Path.DirectorySeparatorChar)));if(!path.StartsWith(root,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("media-path-invalid");return path;}

    private void Finish(string jobId, string recordingId, string status, string? reason, bool hasMedia, string? path,
        FileIdentity? identity, bool coverageUncertain = false)
    {
        try
        {
            var title = store.Db.Scalar<string>("SELECT COALESCE(title,'') FROM jobs WHERE id=?", jobId);
            var gaps = store.Db.Scalar<long>("SELECT COUNT(*) FROM gaps WHERE recording_id=?", recordingId);
            var level = status == "complete" ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level, "Recording finished {RecordingId} \"{Title}\" status={Status} reason={Reason} gaps={Gaps} media={HasMedia} uncertain={Uncertain}",
                recordingId, title, status, reason ?? "-", gaps, hasMedia, coverageUncertain);
        }
        catch (Exception) { }
        var finish = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); store.Db.Transaction(() => { store.Db.Execute("UPDATE recordings SET status=?,finished_ms=COALESCE(finished_ms,?),has_media=?,published_path=?,published_volume=?,published_file_id=?,coverage_uncertain=MAX(coverage_uncertain,?),version=version+1 WHERE id=?", status, finish, hasMedia, path, identity?.Volume, identity?.FileId, coverageUncertain, recordingId); store.Db.Execute("UPDATE jobs SET state=?,reason=?,version=version+1 WHERE id=?", status, reason, jobId); });
    }

    private async Task<bool> Probe(string path,string leaseId,CancellationToken ct)
    {
        var start = new ProcessStartInfo(ffprobe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }; foreach (var arg in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", path }) start.ArgumentList.Add(arg);
        using var process = StartOwnedWorker(start,leaseId,"probe",ffprobe);using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));var outputTask=process.StandardOutput.ReadToEndAsync(deadline.Token);var errors=DrainDiagnostics(process.StandardError);try{await process.WaitForExitAsync(deadline.Token);}catch(OperationCanceledException)when(!ct.IsCancellationRequested){if(!await StopExactProcess(process)){store.Db.Execute("UPDATE ingest_leases SET state='lost',worker_state='uncertain' WHERE id=?",leaseId);throw new ProcessOwnershipUncertainException();}MarkWorkerExited(leaseId);return false;}var output=await outputTask;await errors;MarkWorkerExited(leaseId);return process.ExitCode == 0 && double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) && duration > 0;
    }
}
