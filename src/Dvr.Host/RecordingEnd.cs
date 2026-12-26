namespace Dvr.Host;

// When a running recording has to stop. The owner can stop it or make it longer, and a guide update can move the end,
// so the booking is read again every second.
internal sealed class RecordingEnd : IDisposable
{
    private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(1);
    private readonly CancellationTokenSource over = new();
    private readonly NativeSqlite db;
    private readonly string jobId;
    private readonly Timer timer;
    private long endMs;

    internal RecordingEnd(NativeSqlite db, string jobId, long endMs)
    {
        this.db = db; this.jobId = jobId; this.endMs = endMs;
        timer = new Timer(_ => Look());
        Look();
    }

    internal DateTimeOffset At => DateTimeOffset.FromUnixTimeMilliseconds(Volatile.Read(ref endMs));

    // Cancelled as soon as the end is reached.
    internal CancellationToken Over => over.Token;

    public static implicit operator DateTimeOffset(RecordingEnd end) => end.At;

    // Waits, but no longer than the recording lasts.
    internal async Task Wait(TimeSpan time, CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, Over);
        try { await Task.Delay(time, either.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private void Look()
    {
        try
        {
            if (db.Scalar<long?>("SELECT end_ms FROM jobs WHERE id=?", jobId) is { } now) Volatile.Write(ref endMs, now);
        }
        catch (Exception ex) when (ex is NativeSqliteException or ObjectDisposedException) { } // the end that was known still counts
        try
        {
            var left = At - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero) over.Cancel();
            else timer.Change(left < LookEvery ? left + TimeSpan.FromMilliseconds(1) : LookEvery, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) { }
    }

    // The token source has no timer of its own, so leaving it to the garbage collector costs nothing
    // and a wait that is just ending can still look at it.
    public void Dispose() => timer.Dispose();
}
