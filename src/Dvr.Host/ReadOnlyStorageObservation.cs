using System.ComponentModel;
using System.Diagnostics;
using System.Security;

namespace Dvr.Host;

internal sealed record RecordingStoragePolicy(
    long Version, bool Approved, long? ReserveBytes, long? QuotaBytes,
    string? RootVolume, string? RootFileId);

internal sealed record RecordingStorageObservation(string? Blocker, long StartedTimestamp)
{
    internal bool Expired => Stopwatch.GetElapsedTime(StartedTimestamp) > TimeSpan.FromSeconds(5);
}

// Advisory metadata observation only. Never creates a directory or invokes StorageGate.Check.
internal sealed class ReadOnlyStorageObservation(DvrStore store)
{
    private const int MaximumEntries = 100000;
    private const int MaximumDepth = 64;
    // Adding up the DVR's own files takes long on a busy drive or in a big library. A booking waits this long for it and
    // then goes by the last count, or without one: the recorder checks the space itself before and while it records.
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(2);
    internal Func<string, long> Count { get; init; } = Measure;
    private static readonly TimeSpan ScanLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CountKeeps = TimeSpan.FromMinutes(10);

    private sealed record Usage(long Bytes, string? Blocker);
    private sealed record Scan(string Root, FileIdentity Identity, Task<Usage> Work);
    private readonly object gate = new();
    private Scan? running;
    private (string Root, FileIdentity Identity, Usage Usage, long At)? last;

    internal RecordingStorageObservation Observe(RecordingStoragePolicy policy, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (!policy.Approved || policy.ReserveBytes is not long reserve || policy.QuotaBytes is not long quota
            || reserve < 0 || quota <= reserve)
            return new("storage-policy-not-configured", started);
        quota = Math.Min(quota,store.CaptureQuotaCap ?? store.ArchiveVolumeCap ?? long.MaxValue);
        // Do not touch an unapproved root, including checking its existence.
        if (string.IsNullOrEmpty(policy.RootVolume) || string.IsNullOrEmpty(policy.RootFileId))
            return new("storage-root-identity-unavailable", started);

        try
        {
            var root = store.MediaRoot;
            var expected = new FileIdentity(policy.RootVolume, policy.RootFileId);
            if (store.NewCaptureSpool is { } spool)
            {
                root = CaptureSpool.ConfiguredPath(store,spool);
                expected = OwnedFileDeletion.ReadDirectory(root);
                quota = store.SpoolLimit;
            }
            ct.ThrowIfCancellationRequested();
            if (OwnedFileDeletion.ReadDirectory(root) != expected)
                return new("storage-root-identity-changed", started);
            var usage = CurrentUsage(root, expected, ct);
            // The folder and the free space are read now, however long the count took, so the answer is as old as this.
            started = Stopwatch.GetTimestamp();
            var available = Volumes.FreeBytes(root);
            if (OwnedFileDeletion.ReadDirectory(root) != expected)
                return new("storage-root-identity-changed", started);
            ct.ThrowIfCancellationRequested();
            if (usage?.Blocker is { } blocker) return new(blocker, started);
            if (usage is { Bytes: var used } && (used >= quota || store.NewCaptureSpool != null && quota-used < 1024*1024)) return new("dvr-quota-exceeded", started);
            if (available < reserve) return new("free-space-reserve-reached", started);
            return new(null, started);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or Win32Exception or SecurityException or ArgumentException or NotSupportedException)
        {
            return new("storage-observation-unavailable", started);
        }
        catch (OverflowException)
        {
            return new("storage-observation-unavailable", started);
        }
        catch (ScheduleException ex) { return new(ex.Message, started); }
        catch (InvalidOperationException)
        {
            // ReadDirectory refuses reparses and roots resolving elsewhere.
            return new("storage-root-unverifiable", started);
        }
    }

    // A fresh count if it is ready in time, else the last recent one, else null. A count that takes longer goes on by
    // itself, one at a time, so that the next booking has it.
    private Usage? CurrentUsage(string root, FileIdentity identity, CancellationToken ct)
    {
        Scan scan;
        lock (gate)
        {
            if (running is not { } current || current.Work.IsCompleted || current.Root != root || current.Identity != identity)
                running = new(root, identity, Task.Factory.StartNew(() => CountAndKeep(root, identity),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            scan = running;
        }
        if (Task.WaitAny([scan.Work], (int)Patience.TotalMilliseconds, ct) == 0)
        {
            try { return scan.Work.GetAwaiter().GetResult(); }
            catch (TimeoutException) { /* As good as not finished. */ }
        }
        lock (gate)
            return last is { } kept && kept.Root == root && kept.Identity == identity
                && Stopwatch.GetElapsedTime(kept.At) <= CountKeeps ? kept.Usage : null;
    }

    private Usage CountAndKeep(string root, FileIdentity identity)
    {
        Usage usage;
        try { usage = new(Count(root), null); }
        catch (StorageObservationFailure failure) { usage = new(0, failure.Code); }
        lock (gate) last = (root, identity, usage, Stopwatch.GetTimestamp());
        return usage;
    }

    private static long Measure(string root)
    {
        var started = Stopwatch.GetTimestamp();
        var pending = new Stack<(string Path, int Depth, FileIdentity Identity)>();
        pending.Push((root, 0, OwnedFileDeletion.ReadDirectory(root)));
        var entries = 0;
        long used = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false, IgnoreInaccessible = false,
            AttributesToSkip = 0, ReturnSpecialDirectories = false
        };
        while (pending.TryPop(out var directory))
        {
            CheckLimit(started);
            if (directory.Depth > 0 && !Directory.Exists(directory.Path)) continue; // Deleted while counting.
            if (OwnedFileDeletion.ReadDirectory(directory.Path) != directory.Identity)
                throw new StorageObservationFailure("storage-root-unverifiable");
            foreach (var path in Directory.EnumerateFileSystemEntries(directory.Path, "*", options))
            {
                CheckLimit(started);
                if (++entries > MaximumEntries)
                    throw new StorageObservationFailure("storage-observation-limit");
                try
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new StorageObservationFailure("storage-root-unverifiable");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (directory.Depth >= MaximumDepth)
                            throw new StorageObservationFailure("storage-observation-limit");
                        pending.Push((path, directory.Depth + 1, OwnedFileDeletion.ReadDirectory(path)));
                    }
                    else
                    {
                        var before = OwnedFileDeletion.ReadFile(path);
                        var length = new FileInfo(path).Length;
                        if (OwnedFileDeletion.ReadFile(path) != before ||
                            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                            throw new StorageObservationFailure("storage-root-unverifiable");
                        used = checked(used + length);
                    }
                }
                // Recordings come and go during a long count; one that is gone uses no space.
                catch (Exception gone) when (gone is IOException or Win32Exception && !Path.Exists(path)) { }
            }
            if (OwnedFileDeletion.ReadDirectory(directory.Path) != directory.Identity)
                throw new StorageObservationFailure("storage-root-unverifiable");
        }
        return used;
    }

    private static void CheckLimit(long started)
    {
        if (Stopwatch.GetElapsedTime(started) > ScanLimit) throw new TimeoutException();
    }

    private sealed class StorageObservationFailure(string code) : Exception
    {
        internal string Code { get; } = code;
    }
}
