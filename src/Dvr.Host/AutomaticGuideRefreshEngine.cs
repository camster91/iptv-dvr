namespace Dvr.Host;

internal sealed record RefreshDispatchResult(string Code, bool Succeeded, bool OutcomeUnknown)
{
    internal static readonly RefreshDispatchResult Ok = new("ok", true, false);
    internal static readonly RefreshDispatchResult Unknown = new("machine-command-outcome-unknown", false, true);
}

internal interface IAutomaticGuideRefreshStore
{
    long NowMs { get; }
    bool SelectDue(long cutoffMs, long nowMs, out AutomaticGuideRefreshCandidate candidate);
    bool TryBegin(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs);
    void CompleteSuccess(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs);
    void CompleteFiniteFailure(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, string code, long retryAtMs, long nowMs);
    void MarkUnknownInMemory(AutomaticGuideRefreshCandidate candidate);
}

internal sealed class AutomaticGuideRefreshEngine(AutomaticGuideRefreshOptions options)
{
    private int running;
    private int suspended;
    private int unknown;

    // Something went wrong that this engine doesn't get past by itself. The worker sorts it out and starts a new one.
    internal bool Stopped => Volatile.Read(ref suspended) != 0 || Volatile.Read(ref unknown) != 0;

    internal void RunOnce(AutomaticGuideRefreshActor? actor, IAutomaticGuideRefreshStore store,
        Func<AutomaticGuideRefreshCandidate, RefreshDispatchResult> dispatch)
    {
        // A local unknown outcome is an absolute fence: do not even read the clock.
        if (Volatile.Read(ref suspended) != 0 || Volatile.Read(ref unknown) != 0 || !options.Enabled || actor is null) return;
        if (Interlocked.Exchange(ref running, 1) != 0) return;
        try
        {
            if (Volatile.Read(ref suspended) != 0 || Volatile.Read(ref unknown) != 0) return;
            long now;
            AutomaticGuideRefreshCandidate candidate;
            try
            {
                now = store.NowMs;
                if (!store.SelectDue(AutomaticGuideRefreshPolicy.Cutoff(now, options.IntervalHours), now, out candidate)) return;
                if (!store.TryBegin(actor, candidate, now)) return;
            }
            catch
            {
                Volatile.Write(ref suspended, 1);
                return;
            }

            RefreshDispatchResult result;
            try { result = dispatch(candidate); }
            catch
            {
                LatchUnknown(candidate, store);
                return;
            }
            if (result.OutcomeUnknown)
            {
                LatchUnknown(candidate, store);
                return;
            }
            try
            {
                var completedMs = store.NowMs;
                if (result.Succeeded) store.CompleteSuccess(actor, candidate, completedMs);
                else store.CompleteFiniteFailure(actor, candidate, AutomaticGuideRefreshCodes.SafeFinite(result.Code),
                    AutomaticGuideRefreshPolicy.RetryAt(completedMs, options.IntervalHours), completedMs);
            }
            catch
            {
                // Completion may have reached durable storage. Never perform a follow-up query or retry.
                Volatile.Write(ref suspended, 1);
            }
        }
        finally { Volatile.Write(ref running, 0); }
    }

    private void LatchUnknown(AutomaticGuideRefreshCandidate candidate, IAutomaticGuideRefreshStore store)
    {
        // Set this before the sole permitted in-memory notification. Any later tick is SQL-free.
        Volatile.Write(ref unknown, 1);
        try { store.MarkUnknownInMemory(candidate); }
        catch { /* The durable intent was written before dispatch; no store recovery is safe. */ }
    }
}
