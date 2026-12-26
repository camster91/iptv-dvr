using Dvr.Host;

var tests = new AutomaticGuideRefreshTests();
tests.DefaultOffDoesNotReadOrDispatch();
tests.IntervalIsStrictlyBounded();
tests.SelectsStaleProviderBeyondFirstForty();
tests.FiniteFailureRetainsBackoffAcrossEngineRestart();
tests.ConcurrentTicksDispatchOnce();
tests.UnknownLatchesBeforeAnyFurtherStoreAccess();
tests.DispatchExceptionLatchesBeforeAnyFurtherStoreAccess();
tests.StoreFailureSuspendsWithoutASecondStoreAccess();
tests.FiniteInventoryIsClosed();
Console.WriteLine("AutomaticGuideRefresh runner: 9 cases passed");

sealed class AutomaticGuideRefreshTests
{
    private const long Hour = 60L * 60 * 1000;
    private static readonly AutomaticGuideRefreshActor Actor = new("operator", 1);
    private static readonly AutomaticGuideRefreshOptions Enabled = new(true, 6, 0);

    public void DefaultOffDoesNotReadOrDispatch()
    {
        var store = new RejectingStore();
        new AutomaticGuideRefreshEngine(new(false, 6, 0)).RunOnce(Actor, store, _ => throw new Exception("dispatch"));
        Equal(0, store.Calls);
    }

    public void IntervalIsStrictlyBounded()
    {
        Equal(6, AutomaticGuideRefreshPolicy.IntervalHours(0));
        Equal(6, AutomaticGuideRefreshPolicy.IntervalHours(6));
        Equal(24, AutomaticGuideRefreshPolicy.IntervalHours(99));
        Equal(long.MaxValue, AutomaticGuideRefreshPolicy.RetryAt(long.MaxValue - 1, 24));
    }

    public void SelectsStaleProviderBeyondFirstForty()
    {
        var candidates = Enumerable.Range(0, 40)
            .Select(i => new AutomaticGuideRefreshCandidate($"fresh-{i:D2}", 1, 100 * Hour, null, null))
            .Append(new AutomaticGuideRefreshCandidate("oldest", 1, 0, null, null)).ToArray();
        var store = new MemoryStore(candidates);
        new AutomaticGuideRefreshEngine(Enabled).RunOnce(Actor, store, _ => RefreshDispatchResult.Ok);
        Equal("oldest", store.BegunSource ?? "");
    }

    public void FiniteFailureRetainsBackoffAcrossEngineRestart()
    {
        var store = new MemoryStore(new AutomaticGuideRefreshCandidate("provider", 1, 0, null, null));
        new AutomaticGuideRefreshEngine(Enabled).RunOnce(Actor, store,
            _ => new RefreshDispatchResult("source-http-rejected", false, false));
        Equal("source-http-rejected", store.Code);
        Equal(1, store.Dispatches);
        new AutomaticGuideRefreshEngine(Enabled).RunOnce(Actor, store, _ => RefreshDispatchResult.Ok);
        Equal(1, store.Dispatches);
    }

    public void ConcurrentTicksDispatchOnce()
    {
        var store = new MemoryStore(new AutomaticGuideRefreshCandidate("provider", 1, 0, null, null));
        var engine = new AutomaticGuideRefreshEngine(Enabled);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = Task.Run(() => engine.RunOnce(Actor, store, _ =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(2))) throw new Exception("release-timeout");
            return RefreshDispatchResult.Ok;
        }));
        try
        {
            True(entered.Wait(TimeSpan.FromSeconds(2)), "first-dispatch-not-entered");
            engine.RunOnce(Actor, store, _ => throw new Exception("second-dispatch"));
        }
        finally { release.Set(); }
        True(first.Wait(TimeSpan.FromSeconds(2)), "first-dispatch-not-finished");
        Equal(1, store.Dispatches);
    }

    public void UnknownLatchesBeforeAnyFurtherStoreAccess()
    {
        var store = new RejectingAfterUnknownStore();
        var engine = new AutomaticGuideRefreshEngine(Enabled);
        engine.RunOnce(Actor, store, _ => RefreshDispatchResult.Unknown);
        Equal(1, store.MarkUnknownCalls);
        Equal(3, store.Calls); // clock, selection, durable begin only
        engine.RunOnce(Actor, store, _ => throw new Exception("later-dispatch"));
        Equal(3, store.Calls);
    }

    public void DispatchExceptionLatchesBeforeAnyFurtherStoreAccess()
    {
        var store = new RejectingAfterUnknownStore();
        var engine = new AutomaticGuideRefreshEngine(Enabled);
        engine.RunOnce(Actor, store, _ => throw new InvalidOperationException("synthetic"));
        Equal(1, store.MarkUnknownCalls);
        Equal(3, store.Calls);
        engine.RunOnce(Actor, store, _ => RefreshDispatchResult.Ok);
        Equal(3, store.Calls);
    }

    public void StoreFailureSuspendsWithoutASecondStoreAccess()
    {
        var store = new RejectingStore { ThrowOnCall = 2 };
        var engine = new AutomaticGuideRefreshEngine(Enabled);
        engine.RunOnce(Actor, store, _ => RefreshDispatchResult.Ok);
        Equal(2, store.Calls);
        engine.RunOnce(Actor, store, _ => RefreshDispatchResult.Ok);
        Equal(2, store.Calls);
    }

    public void FiniteInventoryIsClosed()
    {
        foreach (var code in new[]
        {
            "source-http-rejected", "provider-not-found", "provider-version-invalid",
            "provider-id-invalid", "provider-disabled", "provider-version-changed",
            "machine-actor-revoked", "metadata-refresh-busy", "metadata-refresh-cancelled",
            "metadata-refresh-timeout", "automatic-refresh-precondition-changed"
        }) True(AutomaticGuideRefreshCodes.IsFinite(code), "missing-finite-code-" + code);
        True(!AutomaticGuideRefreshCodes.IsFinite("exception password=secret"), "raw-code-accepted");
    }

    private static void Equal<T>(T expected, T actual) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool value, string code) { if (!value) throw new Exception(code); }
}

sealed class MemoryStore(params AutomaticGuideRefreshCandidate[] initial) : IAutomaticGuideRefreshStore
{
    private readonly List<AutomaticGuideRefreshCandidate> candidates = initial.ToList();
    private string? inFlight;
    public int Dispatches { get; private set; }
    public string? BegunSource { get; private set; }
    public string Code { get; private set; } = "automatic-refresh-not-due";
    public long NowMs => 100 * 60 * 60 * 1000;
    public bool SelectDue(long cutoffMs, long nowMs, out AutomaticGuideRefreshCandidate candidate)
    {
        candidate = candidates.Where(x => x.LastImportMs < cutoffMs && (x.NextRetryMs is null || x.NextRetryMs <= nowMs))
            .OrderBy(x => x.NextRetryMs ?? 0).ThenBy(x => x.LastImportMs).ThenBy(x => x.SourceId, StringComparer.Ordinal).FirstOrDefault()!;
        return candidate is not null && inFlight is null;
    }
    public bool TryBegin(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs)
    {
        if (inFlight is not null) return false;
        inFlight = candidate.SourceId; BegunSource = candidate.SourceId; Dispatches++; Code = "machine-command-outcome-unknown"; return true;
    }
    public void CompleteSuccess(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs)
    {
        Code = "ok"; inFlight = null; Replace(candidate with { LastImportMs = nowMs, NextRetryMs = null });
    }
    public void CompleteFiniteFailure(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, string code, long retryAtMs, long nowMs)
    {
        Code = code; inFlight = null; Replace(candidate with { NextRetryMs = retryAtMs });
    }
    public void MarkUnknownInMemory(AutomaticGuideRefreshCandidate candidate) { }
    private void Replace(AutomaticGuideRefreshCandidate candidate) => candidates[candidates.FindIndex(x => x.SourceId == candidate.SourceId)] = candidate;
}

sealed class RejectingStore : IAutomaticGuideRefreshStore
{
    public int Calls { get; private set; }
    public int ThrowOnCall { get; init; } = 1;
    private void Call() { if (++Calls >= ThrowOnCall) throw new InvalidOperationException("store-rejected"); }
    public long NowMs { get { Call(); return 1; } }
    public bool SelectDue(long cutoffMs, long nowMs, out AutomaticGuideRefreshCandidate candidate) { Call(); candidate = default!; return false; }
    public bool TryBegin(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs) { Call(); return false; }
    public void CompleteSuccess(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs) => Call();
    public void CompleteFiniteFailure(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, string code, long retryAtMs, long nowMs) => Call();
    public void MarkUnknownInMemory(AutomaticGuideRefreshCandidate candidate) => Call();
}

sealed class RejectingAfterUnknownStore : IAutomaticGuideRefreshStore
{
    public int Calls { get; private set; }
    public int MarkUnknownCalls { get; private set; }
    private void Call() { Calls++; if (MarkUnknownCalls != 0) throw new Exception("store-touched-after-unknown"); }
    public long NowMs { get { Call(); return 100 * 60 * 60 * 1000; } }
    public bool SelectDue(long cutoffMs, long nowMs, out AutomaticGuideRefreshCandidate candidate)
    { Call(); candidate = new("provider", 1, 0, null, null); return true; }
    public bool TryBegin(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs) { Call(); return true; }
    public void CompleteSuccess(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs) => Call();
    public void CompleteFiniteFailure(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, string code, long retryAtMs, long nowMs) => Call();
    public void MarkUnknownInMemory(AutomaticGuideRefreshCandidate candidate) { MarkUnknownCalls++; }
}
