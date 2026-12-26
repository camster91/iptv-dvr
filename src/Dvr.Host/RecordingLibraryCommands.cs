namespace Dvr.Host;

internal sealed class LibraryCommandRefusal(int status, string code) : Exception
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
}

internal sealed class LibraryCommandOutcomeUnknown : Exception { }

internal sealed record KeepReceipt(string RecordingId, bool Keep, long RecordingVersion);
internal sealed record CancelReceipt(string JobId, string RecordingId, string State, long JobVersion, long RecordingVersion);

// Browser entrypoints are called only by the authenticated API group. A machine
// grant is never converted to SessionAuth. Both callers use the same policy.
internal sealed class RecordingLibraryCommands(DvrStore store)
{
    internal KeepReceipt MachineKeep(MachineControlActor actor, string id, long version, bool keep) =>
        Keep(actor, id, version, keep);
    internal KeepReceipt BrowserKeep(string id, bool keep) => Keep(null, id, null, keep);
    internal CancelReceipt MachineCancel(MachineControlActor actor, string id, long jobVersion, long recordingVersion) =>
        Cancel(actor, id, jobVersion, recordingVersion);
    internal CancelReceipt BrowserCancel(string id) => Cancel(null, id, null, null);

    private T Atomic<T>(Func<T> policy)
    {
        try { return store.Db.Transaction(policy); }
        catch (LibraryCommandRefusal) { throw; }
        // Includes BEGIN, SQL, readback and uncertain COMMIT failures. No retry,
        // raw diagnostics, or assertion that rollback established the outcome.
        catch (Exception) { throw new LibraryCommandOutcomeUnknown(); }
    }

    private static LibraryCommandRefusal Conflict(string code) => new(409, code);
    private static long Version(IReadOnlyDictionary<string, object?> row) =>
        row["version"] is long version && version > 0 && version < long.MaxValue
            ? version : throw Conflict("machine-command-version-unavailable");

    private KeepReceipt Keep(MachineControlActor? actor, string id, long? expectedVersion, bool keep) => Atomic(() =>
    {
        actor?.RequireCurrent(store);
        var row = store.Db.Query("SELECT id,version,deletion_state FROM recordings WHERE id=? COLLATE BINARY", id).SingleOrDefault();
        if (row is null) throw new LibraryCommandRefusal(404, "recording-not-found");
        var version = Version(row);
        if (expectedVersion.HasValue && expectedVersion.Value != version) throw Conflict("recording-version-changed");
        if (row["deletion_state"] is not string deletion || deletion is not ("none" or "failed"))
            throw Conflict("recording-not-keepable");
        if (store.Db.Execute("UPDATE recordings SET keep_flag=?,deletion_state=CASE WHEN deletion_state='failed' THEN 'none' ELSE deletion_state END,version=version+1 WHERE id=? COLLATE BINARY AND version=? AND deletion_state IN ('none','failed')", keep, id, version) != 1)
            throw new InvalidOperationException();
        var result = store.Db.Query("SELECT id,keep_flag,version FROM recordings WHERE id=? COLLATE BINARY", id).Single();
        if (result["id"] is not string actualId || actualId != id || result["keep_flag"] is not long flag
            || flag != (keep ? 1L : 0L) || result["version"] is not long actualVersion || actualVersion != version + 1)
            throw new InvalidOperationException();
        return new KeepReceipt(actualId, flag == 1, actualVersion);
    });

    private CancelReceipt Cancel(MachineControlActor? actor, string id, long? expectedJobVersion, long? expectedRecordingVersion) => Atomic(() =>
    {
        actor?.RequireCurrent(store);
        var job = store.Db.Query("SELECT id,recording_id,state,version FROM jobs WHERE id=? COLLATE BINARY", id).SingleOrDefault();
        if (job is null) throw new LibraryCommandRefusal(404, "job-not-found");
        if (job["recording_id"] is not string recordingId) throw Conflict("job-not-cancellable");
        var recording = store.Db.Query("SELECT id,job_id,status,capture_phase,deletion_state,version FROM recordings WHERE id=? COLLATE BINARY", recordingId).SingleOrDefault();
        if (recording is null) throw new LibraryCommandRefusal(404, "recording-not-found");
        var jv = Version(job);
        var rv = Version(recording);
        if (expectedJobVersion.HasValue && expectedJobVersion.Value != jv) throw Conflict("job-version-changed");
        if (expectedRecordingVersion.HasValue && expectedRecordingVersion.Value != rv) throw Conflict("recording-version-changed");
        if (job["state"] is string state && state == "recording") throw Conflict("recording-stop-pending-not-supported");
        if (job["state"] is not string scheduled || scheduled != "scheduled"
            || recording["job_id"] is not string linkedJob || linkedJob != id
            || recording["status"] is not string status || status is not ("scheduled" or "growing")
            || recording["capture_phase"] is not string phase || phase != "scheduled"
            || recording["deletion_state"] is not string deletion || deletion != "none")
            throw Conflict("job-not-cancellable");
        // No producer lifecycle is changed here. Without an established shared
        // closed-owner predicate, any associated ingest history fails closed.
        if (store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE job_id=? COLLATE BINARY", id) != 0)
            throw Conflict("job-not-cancellable");
        // All refusal predicates precede the first write under BEGIN IMMEDIATE.
        if (store.Db.Execute("UPDATE jobs SET state='cancelled',reason='cancelled-by-user',version=version+1 WHERE id=? COLLATE BINARY AND recording_id=? COLLATE BINARY AND state='scheduled' AND version=?", id, recordingId, jv) != 1)
            throw new InvalidOperationException();
        if (store.Db.Execute("UPDATE recordings SET status='cancelled',capture_phase='cancelled',finished_ms=?,version=version+1 WHERE id=? COLLATE BINARY AND job_id=? COLLATE BINARY AND status IN ('scheduled','growing') AND capture_phase='scheduled' AND deletion_state='none' AND version=?", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), recordingId, id, rv) != 1)
            throw new InvalidOperationException();
        var result = store.Db.Query("SELECT j.id AS job_id,j.recording_id,j.state,j.version AS job_version,r.status,r.version AS recording_version FROM jobs j JOIN recordings r ON r.id=j.recording_id AND r.job_id=j.id WHERE j.id=? COLLATE BINARY", id).Single();
        if (result["job_id"] is not string actualJob || actualJob != id
            || result["recording_id"] is not string actualRecording || actualRecording != recordingId
            || result["state"] is not string actualState || actualState != "cancelled"
            || result["status"] is not string actualStatus || actualStatus != "cancelled"
            || result["job_version"] is not long actualJv || actualJv != jv + 1
            || result["recording_version"] is not long actualRv || actualRv != rv + 1)
            throw new InvalidOperationException();
        return new CancelReceipt(actualJob, actualRecording, actualState, actualJv, actualRv);
    });
}
