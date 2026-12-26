namespace Dvr.Host;

internal sealed class ActivityRefusal(int status, string code) : Exception(code)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
}

internal sealed record ActivityGateSnapshot(string Phase, int ActiveOperations);
internal sealed record ActivityHold(Guid Id, DateTimeOffset ExpiresAtUtc);
internal sealed record ActivityQuiescenceRequest(int DrainTimeoutMs, int HoldMs);

internal sealed class ActivityAdmission
{
    private readonly object gate = new();
    private int active;
    private int work;
    private int intake;
    private string phase = "open";
    private Guid? owner;
    private long heldUntil;
    private TaskCompletionSource<bool>? drained;

    internal IDisposable? TryEnter(out ActivityRefusal? refusal) => TryEnter(false, out refusal);

    internal IDisposable? TryEnterIntake(out ActivityRefusal? refusal) => TryEnter(true, out refusal);

    private IDisposable? TryEnter(bool isIntake, out ActivityRefusal? refusal)
    {
        lock (gate)
        {
            Expire();
            refusal = phase != "open" ? new(503, "activity-quiescing")
                : (isIntake ? intake >= 16 : work >= 128)
                    ? new(503, "activity-capacity-exceeded") : null;
            if (refusal is not null) return null;
            if (isIntake) intake++; else work++;
            active++;
            return new Entry(this, isIntake);
        }
    }

    internal ActivityGateSnapshot Snapshot()
    {
        lock (gate)
        {
            Expire();
            return new(phase, active);
        }
    }

    internal async Task<ActivityHold> BeginAsync(int drainTimeoutMs, int holdMs, CancellationToken ct)
    {
        if (drainTimeoutMs is < 1 or > 5000 || holdMs is < 1 or > 30000)
            throw new ActivityRefusal(422, "activity-quiescence-invalid");
        Guid id;
        Task waiting;
        lock (gate)
        {
            Expire();
            ct.ThrowIfCancellationRequested();
            if (phase != "open" || owner is not null) throw new ActivityRefusal(409, "activity-quiescence-conflict");
            id = Guid.NewGuid();
            owner = id;
            phase = "draining";
            drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (active == 0) drained.TrySetResult(true);
            waiting = drained.Task;
        }
        try
        {
            await waiting.WaitAsync(TimeSpan.FromMilliseconds(drainTimeoutMs), ct);
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                if (phase != "draining" || owner != id) throw new ActivityRefusal(404, "activity-quiescence-not-found");
                phase = "held";
                heldUntil = Environment.TickCount64 + holdMs;
                return new(id, DateTimeOffset.UtcNow.AddMilliseconds(holdMs));
            }
        }
        catch (TimeoutException)
        {
            Release(id);
            throw new ActivityRefusal(503, "activity-drain-timeout");
        }
        catch
        {
            Release(id);
            throw;
        }
    }

    internal bool IsHeldBy(Guid id)
    {
        lock (gate)
        {
            Expire();
            return phase == "held" && owner == id;
        }
    }

    // Internal terminal consumer only; no public callback or stop surface.
    internal void ConsumeHeld(Guid id, Action validate,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime)
    {
        lock (gate)
        {
            Expire();
            if (phase != "held" || owner != id || active != 0)
                throw new ActivityRefusal(409, "terminal-quiescence-refused");
            // Validation failures preserve the hold. Keep admission locked
            // through the actual lifetime signal and all synchronous callbacks.
            validate();
            Expire();
            if (phase != "held" || owner != id || active != 0)
                throw new ActivityRefusal(409, "terminal-quiescence-refused");
            phase = "terminal";
            // Retain owner and terminal phase even if StopApplication throws.
            // Release, expiry and obsolete cleanup can never reopen admission.
            lifetime.StopApplication();
        }
    }

    internal bool Release(Guid id)
    {
        lock (gate)
        {
            Expire();
            if (phase == "terminal" || owner != id) return false;
            Open();
            return true;
        }
    }

    private void Expire()
    {
        if (phase == "held" && Environment.TickCount64 >= heldUntil) Open();
    }

    private void Open()
    {
        owner = null;
        phase = "open";
        heldUntil = 0;
        drained?.TrySetResult(true);
        drained = null;
    }

    private void Exit(bool isIntake)
    {
        lock (gate)
        {
            Expire();
            if (isIntake) intake--; else work--;
            active--;
            if (active == 0) drained?.TrySetResult(true);
        }
    }

    private sealed class Entry(ActivityAdmission admission, bool isIntake) : IDisposable
    {
        private ActivityAdmission? current = admission;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.Exit(isIntake);
    }
}

internal sealed class ActivityBeginResult(DvrStore store, ActivityHold hold) : IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        var completed = false;
        using var cancellation = context.RequestAborted.Register(() => { store.Activity.Release(hold.Id); });
        try
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            if (!store.Activity.IsHeldBy(hold.Id))
            {
                await WriteNotFoundAsync(context);
                return;
            }
            var activity = ControlReadModels.Activity(store);
            // This receipt is a snapshot; it does not authorize stopping.
            if (!store.Activity.IsHeldBy(hold.Id))
            {
                await WriteNotFoundAsync(context);
                return;
            }
            await context.Response.WriteAsJsonAsync(new
            {
                activity.QuiescenceState,
                activity.ActiveOperations,
                activity.BrowserPlaybackLeases,
                activity.MachinePlaybackLeases,
                activity.MachinePlaybackState,
                activity.UnreleasedIngestLeases,
                activity.UnresolvedFinalizationOutputs,
                activity.ActiveJobs,
                activity.FutureScheduledJobs,
                activity.CanStop,
                activity.StopAuthorization,
                activity.AdmissionCoverage,
                hold.Id,
                hold.ExpiresAtUtc
            }, cancellationToken: context.RequestAborted);
            await context.Response.CompleteAsync();
            context.RequestAborted.ThrowIfCancellationRequested();
            completed = true;
        }
        finally
        {
            if (!completed) store.Activity.Release(hold.Id);
        }
    }

    private static Task WriteNotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return context.Response.WriteAsJsonAsync(
            new { code = "activity-quiescence-not-found" },
            cancellationToken: context.RequestAborted);
    }
}
