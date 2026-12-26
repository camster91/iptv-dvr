using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dvr.Core;

namespace Dvr.Host;

// After a restart: what was recording is picked up again or closed, and only processes of our own are stopped.
internal sealed partial class RecorderService
{
    private async Task ReconcileInterrupted(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var lease in store.Db.Query("SELECT * FROM ingest_leases WHERE state IN ('active','draining','quarantine','lost')"))
        {
            var closed = VerifyAndStopPriorChild(lease); var jobId = (string)lease["job_id"]!;
            var job = store.Db.Query("SELECT recording_id,end_ms,state FROM jobs WHERE id=?", jobId).SingleOrDefault();
            if (job is not null && (string)job["state"]! == "recording")
            {
                var recordingId = (string)job["recording_id"]!;
                store.Db.Execute("INSERT INTO gaps(id,recording_id,start_ms,end_ms,precision,cause) VALUES(?,?,?,?,?,'backend-restart')", Guid.NewGuid().ToString("N"), recordingId, (long)lease["acquired_ms"]!, now, "unknown");
                store.Db.Execute("UPDATE recordings SET gap_count=gap_count+1,coverage_uncertain=1,version=version+1 WHERE id=?", recordingId);
                if ((long)job["end_ms"]! > now && closed) store.Db.Execute("UPDATE jobs SET state='scheduled',reason='restart-gap',version=version+1 WHERE id=?", jobId);
                else store.Db.Execute("UPDATE jobs SET state=?,reason=?,version=version+1 WHERE id=?", closed ? "partial" : "blocked", closed ? "backend-restarted-after-window" : "prior-worker-ownership-uncertain", jobId);
            }
            if (closed)
            {
                store.Db.Execute("UPDATE ingest_leases SET state='quarantine',local_closed_ms=? WHERE id=?",now,lease["id"]);
                await Task.Delay(TimeSpan.FromSeconds(2),ct);
                store.Db.Execute("UPDATE ingest_leases SET state='released',released_ms=? WHERE id=? AND state='quarantine'",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),lease["id"]);
            }
            else store.Db.Execute("UPDATE ingest_leases SET state='lost' WHERE id=?", lease["id"]);
        }
        if (storage.ConfigurationIssue() is not null) return;
        await ReconcilePublishedAttachments(ct);
        foreach(var job in store.Db.Query("""
            SELECT j.*,r.status FROM jobs j JOIN recordings r ON r.id=j.recording_id
            WHERE (j.state IN ('recording','finalizing') OR r.status IN ('growing','finalizing'))
              AND NOT ((j.state COLLATE BINARY='scheduled'
                AND r.job_id COLLATE BINARY=j.id COLLATE BINARY
                AND r.status COLLATE BINARY='growing'
                AND r.capture_phase COLLATE BINARY='scheduled'
                AND typeof(j.start_ms)='integer' AND j.start_ms>?
                AND typeof(j.end_ms)='integer' AND j.end_ms>j.start_ms
                AND r.started_ms IS NULL AND r.finished_ms IS NULL
                AND r.deletion_state COLLATE BINARY='none'
                AND r.has_media=0 AND r.published_path IS NULL
                AND r.published_volume IS NULL AND r.published_file_id IS NULL
                AND NOT EXISTS (SELECT 1 FROM ingest_leases l WHERE l.job_id COLLATE BINARY=j.id COLLATE BINARY)
                AND NOT EXISTS (SELECT 1 FROM recording_segments s WHERE s.recording_id COLLATE BINARY=r.id COLLATE BINARY)
                AND NOT EXISTS (SELECT 1 FROM recording_epochs e WHERE e.recording_id COLLATE BINARY=r.id COLLATE BINARY)
                AND NOT EXISTS (SELECT 1 FROM gaps g WHERE g.recording_id COLLATE BINARY=r.id COLLATE BINARY)
                AND NOT EXISTS (SELECT 1 FROM finalization_outputs f WHERE f.recording_id COLLATE BINARY=r.id COLLATE BINARY)) IS 1)
            """, now))
        {
            var jobId=(string)job["id"]!;var recordingId=(string)job["recording_id"]!;
            if((string)job["state"]! == "blocked")continue;
            var unreleased=store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IN ('active','draining','quarantine','lost')")>0;
            if(unreleased)continue;
            if((long)job["end_ms"]!>now&&!string.Equals(job["state"] as string,"finalizing",StringComparison.Ordinal)){store.Db.Execute("UPDATE jobs SET state='scheduled',reason='recovered-interrupted-capture',version=version+1 WHERE id=?",jobId);continue;}
            store.Db.Execute("UPDATE jobs SET state='finalizing',reason='recovered-after-window',version=version+1 WHERE id=?",jobId);store.Db.Execute("UPDATE recordings SET status='finalizing',capture_phase='finalizing',coverage_uncertain=1,version=version+1 WHERE id=?",recordingId);
            var leaseId=AcquireFinalizationLease(jobId);if(leaseId is null)continue;
            try
            {
                var working=Path.Combine(CaptureSpool.Root(store,recordingId),".working",recordingId);
                await FinalizeRecording(jobId,recordingId,(string)job["title"]!,1,false,working,leaseId,ct);
                await ReleaseLease(leaseId,ct);
            }
            catch(ProcessOwnershipUncertainException){BlockForUncertainWorker(jobId,recordingId,leaseId);}
            catch(Exception ex) when(CaptureSpool.Find(store,recordingId)!=null && CaptureSpool.Unavailable(ex) && LeaseWorkerVerifiedClosed(leaseId))
            {
                DeferSpoolFinalization(jobId,recordingId,true);
                await ReleaseLease(leaseId,ct);
            }
            catch(Exception ex) when(ex is not OperationCanceledException && LeaseWorkerVerifiedClosed(leaseId)){await LeaveUnfinished(jobId,recordingId,leaseId,ex,ct);}
        }
        MarkMissedJobs(now);
    }

    // One recording that can't be finished must not keep the recorder from starting. What was recorded stays as it is.
    private async Task LeaveUnfinished(string jobId,string recordingId,string leaseId,Exception ex,CancellationToken ct)
    {
        logger.LogError("Recording {RecordingId} could not be finished at the start ({Code})",recordingId,RedactedCode(ex));
        var hasMedia=store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM recording_segments WHERE recording_id=?)",recordingId)==1;
        Finish(jobId,recordingId,"partial","finalization-validation-failed",hasMedia,null,null,true);
        await ReleaseLease(leaseId,ct);
    }

    private bool VerifyAndStopPriorChild(IReadOnlyDictionary<string, object?> lease)
    {
        var workerState=lease["worker_state"] as string??"none";
        var workerPhase=lease["worker_phase"] as string??"legacy";
        if(workerPhase=="legacy"&&(workerState=="uncertain"||string.Equals(lease["state"] as string,"lost",StringComparison.Ordinal)))return false;
        if (lease["child_pid"] is not long pid) return workerState is "none" or "exited";
        var expectedStart = lease["child_started_ms"] as long?;
        try
        {
            using var process = Process.GetProcessById(checked((int)pid));
            if (Reused(process, expectedStart, lease["child_path"] as string ?? ffmpeg)) return true;
            if (expectedStart is null || Math.Abs(new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds() - expectedStart.Value) > 2000) return false;
            var expectedPath=lease["child_path"] as string??ffmpeg;if (!ProcessSupervisor.Runs(process, expectedPath)) return false;
            process.Kill(true); return process.WaitForExit(10_000);
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return ProcessAbsent(checked((int)pid)); }
        // Windows doesn't let anyone look at some of its own programs. One of those can have the number after a restart.
        catch (System.ComponentModel.Win32Exception) { return BeforeThisStart(expectedStart); }
        catch { return false; }
    }

    // Nothing from before the computer started can still be running. Only Windows counts the time asleep, so only there
    // is the moment it started known for sure.
    private static bool BeforeThisStart(long? started) => OperatingSystem.IsWindows() && started is { } at &&
        at < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Environment.TickCount64 - 60_000;

    // Process numbers start over when a container or the computer restarts, so the old number may well be something else
    // by now, even the DVR itself. Another program with another start time was never ours.
    private static bool Reused(Process process, long? started, string path) => process.Id == Environment.ProcessId ||
        started is { } at && Math.Abs(new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds() - at) > 2000
        && !ProcessSupervisor.Runs(process, path);

    private static bool ProcessAbsent(int pid)
    {
        try { using var process=Process.GetProcessById(pid);return process.HasExited; }
        catch(ArgumentException){return true;}
        catch{return false;}
    }

    private string? AcquireFinalizationLease(string jobId, DateTimeOffset? requireIdleUntil = null)
    {
        return store.Db.Transaction(() =>
        {
            if(store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IN ('active','draining','quarantine','lost')")>0)return null;
            if (requireIdleUntil is { } until && (HasUpcomingCapture(until) ||
                store.Db.Scalar<long>("""
                    SELECT EXISTS(SELECT 1 FROM jobs j JOIN recordings r ON r.id=j.recording_id AND r.job_id=j.id
                        WHERE j.id=? AND j.state='partial' AND j.reason IN ('adjacent-recording-segment-playback','archive-finalization-pending')
                            AND r.status='partial' AND r.deletion_state='none' AND r.has_media=1)
                    """, jobId) != 1)) return null;
            var id=Guid.NewGuid().ToString("N");var fence=Interlocked.Increment(ref nextFence)-1;var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms,owner_pid,owner_started_ms,worker_state,worker_phase,worker_generation)VALUES(?,?,?,'active',?,?,?,'none','finalizing',0)",id,jobId,fence,now,Environment.ProcessId,new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime()).ToUnixTimeMilliseconds());return id;
        });
    }

    private void BlockForUncertainWorker(string jobId,string recordingId,string leaseId)
    {
        store.Db.Transaction(()=>{store.Db.Execute("UPDATE ingest_leases SET state='lost',worker_state='uncertain' WHERE id=?",leaseId);store.Db.Execute("UPDATE jobs SET state='blocked',reason='worker-teardown-unverified',version=version+1 WHERE id=?",jobId);store.Db.Execute("UPDATE recordings SET status='finalizing',finished_ms=NULL,coverage_uncertain=1,version=version+1 WHERE id=?",recordingId);});
    }

    private async Task ReconcilePublishedAttachments(CancellationToken ct)
    {
        foreach(var row in store.Db.Query("SELECT f.recording_id,f.final_relative_path,j.id job_id,j.title,j.reason FROM finalization_outputs f JOIN recordings r ON r.id=f.recording_id JOIN jobs j ON j.id=r.job_id WHERE f.state IN ('publishing','published') AND r.published_path IS NULL"))
        {
            if(store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IN ('active','draining','quarantine','lost')")>0)return;
            var jobId=(string)row["job_id"]!;var recordingId=(string)row["recording_id"]!;var leaseId=AcquireFinalizationLease(jobId);if(leaseId is null)return;
            var deferred = row["reason"] as string == "adjacent-recording-segment-playback";
            store.Db.Transaction(() =>
            {
                store.Db.Execute("UPDATE jobs SET state='finalizing',reason=?,version=version+1 WHERE id=?",
                    deferred ? "adjacent-recording-segment-playback" : "recovering-published-output", jobId);
                store.Db.Execute("UPDATE recordings SET status='finalizing',capture_phase='finalizing',version=version+1 WHERE id=?", recordingId);
            });
            try
            {
                var recovered=await RecoverFinalizationOutput(jobId,recordingId,(string)row["final_relative_path"]!,1,deferred,leaseId,ct);
                if(!recovered)Finish(jobId,recordingId,"partial","legacy-publication-invalid",store.Db.Scalar<long>("SELECT COUNT(*) FROM recording_segments WHERE recording_id=?",recordingId)>0,null,null);
                await ReleaseLease(leaseId,ct);
            }
            catch(ProcessOwnershipUncertainException){BlockForUncertainWorker(jobId,recordingId,leaseId);return;}
            catch(Exception ex) when(ex is not OperationCanceledException && LeaseWorkerVerifiedClosed(leaseId)){await LeaveUnfinished(jobId,recordingId,leaseId,ex,ct);}
        }
    }
}
