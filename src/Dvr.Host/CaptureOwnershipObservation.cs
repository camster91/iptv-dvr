using System.Diagnostics;

namespace Dvr.Host;

internal sealed record CaptureWorkerIdentity(string LeaseId, string JobId, long Fence,
    long OwnerPid, long OwnerStartedMs, string Phase, long Generation,
    long ChildPid, long ChildStartedMs, string ChildPath)
{
    internal static CaptureWorkerIdentity? Read(IReadOnlyDictionary<string, object?> row)
    {
        if (row["id"] is not string lease || row["job_id"] is not string job
            || row["fence"] is not long fence || row["owner_pid"] is not long owner
            || row["owner_started_ms"] is not long ownerBirth
            || row["worker_phase"] is not string phase || row["worker_generation"] is not long generation
            || row["child_pid"] is not long child || row["child_started_ms"] is not long childBirth
            || row["child_path"] is not string path || phase != "capture" || generation <= 0)
            return null;
        return new(lease, job, fence, owner, ownerBirth, phase, generation, child, childBirth, path);
    }
}

// The registry entry itself is the unforgeable, per-registration observation token.
internal sealed class CaptureOwnershipObservation(CaptureWorkerIdentity identity,
    Microsoft.Win32.SafeHandles.SafeProcessHandle handle)
{
    internal CaptureWorkerIdentity Identity { get; } = identity;
    internal Microsoft.Win32.SafeHandles.SafeProcessHandle Handle { get; } = handle;
    internal long StartedTimestamp { get; } = Stopwatch.GetTimestamp();
    internal bool Expired => Stopwatch.GetElapsedTime(StartedTimestamp) > TimeSpan.FromSeconds(5);
}
