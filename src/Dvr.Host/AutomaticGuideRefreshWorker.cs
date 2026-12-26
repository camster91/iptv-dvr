namespace Dvr.Host;

internal sealed class AutomaticGuideRefreshWorker : BackgroundService, IAutomaticGuideRefreshStore
{
    private readonly DvrStore store;
    private readonly LocalMcpMetadataService metadata;
    private readonly LocalMcpControlService control;
    private readonly AutomaticGuideRefreshOptions options;
    private AutomaticGuideRefreshEngine engine;
    private bool settled;
    private long stoppedMs;

    public AutomaticGuideRefreshWorker(DvrStore store, LocalMcpMetadataService metadata, LocalMcpControlService control, IConfiguration configuration)
    {
        this.store = store; this.metadata = metadata; this.control = control;
        options = new AutomaticGuideRefreshOptions(configuration.GetValue("Dvr:AutomaticGuideRefreshEnabled", true),
            AutomaticGuideRefreshPolicy.IntervalHours(configuration.GetValue("Dvr:AutomaticGuideRefreshIntervalHours", 6)), checked((long)TimeSpan.FromMinutes(5).TotalMilliseconds));
        engine = new AutomaticGuideRefreshEngine(options);
    }

    public long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            // An exception that escapes from here would stop the whole DVR.
            try { await RunOnce(stoppingToken); }
            catch (NativeSqliteException) { }
            try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    internal Task RunOnce(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.CompletedTask;
        using var admission = store.Activity.TryEnter(out _);
        if (admission is null) return Task.CompletedTask;
        if (!metadata.ScheduleSlot.Wait(0)) return Task.CompletedTask;
        try
        {
            if (options.Enabled && !Ready()) return Task.CompletedTask;
            var configured = control.AutomaticRefreshActor ?? SoleOwner(store);
            var actor = configured is null ? null : new AutomaticGuideRefreshActor(configured.UserId, configured.AuthVersion);
            engine.RunOnce(actor, this, candidate => Dispatch(configured, candidate, cancellationToken));
        }
        finally { metadata.ScheduleSlot.Release(); }
        return Task.CompletedTask;
    }

    // An update that broke off, by a crash, a restart or an error halfway, must not be the last one ever.
    private bool Ready()
    {
        if (engine.Stopped)
        {
            if (stoppedMs == 0) stoppedMs = NowMs;
            if (NowMs < AutomaticGuideRefreshPolicy.RetryAt(stoppedMs, options.IntervalHours)) return false;
        }
        else if (settled) return true;
        if (!Settle(store, NowMs)) return false;
        engine = new AutomaticGuideRefreshEngine(options);
        settled = true; stoppedMs = 0;
        return true;
    }

    // Only one DVR uses this database and the caller holds the schedule slot, so no update is running now. One that is
    // still marked as running has ended, and the provider's own record tells whether it was saved: that is all or nothing.
    internal static bool Settle(DvrStore store, long nowMs)
    {
        if (store.Db.IsInTransaction) return false;
        store.Db.Transaction(() =>
        {
            var run = store.Db.Query("""
                SELECT r.source_id,r.source_version,r.started_ms,s.version,s.last_import_ms FROM automatic_guide_refresh_run r
                LEFT JOIN sources s ON s.id=r.source_id WHERE r.id=1 AND r.source_id IS NOT NULL
                """).SingleOrDefault();
            if (run is null) return;
            var started = run["started_ms"] as long? ?? 0;
            var savedMs = run["last_import_ms"] is long at && at >= started && run["version"] is long version && version > (run["source_version"] as long? ?? 0) ? at : (long?)null;
            var code = savedMs is null ? "metadata-refresh-cancelled" : "ok";
            store.Db.Execute("""
                INSERT INTO automatic_guide_refresh_status(source_id,last_attempt_ms,last_success_ms,next_retry_ms,last_code,quarantined) VALUES(?,?,?,?,?,0)
                ON CONFLICT(source_id) DO UPDATE SET last_code=excluded.last_code,last_success_ms=COALESCE(excluded.last_success_ms,last_success_ms),next_retry_ms=excluded.next_retry_ms,quarantined=0
                """, run["source_id"], started, savedMs, savedMs is null ? nowMs + 15 * 60_000 : null, code);
            store.Db.Execute("UPDATE automatic_guide_refresh_run SET source_id=NULL,source_version=NULL,actor_user_id=NULL,actor_auth_version=NULL,started_ms=NULL,last_code=? WHERE id=1", code);
        });
        return true;
    }

    // Nobody has to be named when the DVR has only one account.
    internal static MachineControlActor? SoleOwner(DvrStore store) =>
        store.Db.Query("SELECT id,auth_version FROM users LIMIT 2") is [var only] ? new((string)only["id"]!, (long)only["auth_version"]!) : null;

    private RefreshDispatchResult Dispatch(MachineControlActor? actor, AutomaticGuideRefreshCandidate candidate, CancellationToken ct)
    {
        if (actor is null) return new("machine-actor-revoked", false, false);
        try
        {
            metadata.RefreshForMachineActorAsync(actor, candidate.SourceId, candidate.SourceVersion, ct).GetAwaiter().GetResult();
            return RefreshDispatchResult.Ok;
        }
        catch (LibraryCommandOutcomeUnknown) { return RefreshDispatchResult.Unknown; }
        catch (LibraryCommandRefusal refusal) { return new(AutomaticGuideRefreshCodes.SafeFinite(refusal.Code), false, false); }
        catch (LocalMcpMetadataException failure) { return new(AutomaticGuideRefreshCodes.SafeFinite(failure.Code), false, false); }
        catch (OperationCanceledException) { return new("metadata-refresh-cancelled", false, false); }
        catch { return RefreshDispatchResult.Unknown; }
    }

    public bool SelectDue(long cutoffMs, long nowMs, out AutomaticGuideRefreshCandidate candidate)
    {
        candidate = default!;
        var row = store.Db.Query("SELECT s.id,s.version,COALESCE(s.last_import_ms,0) last_import_ms,r.next_retry_ms,r.last_code FROM sources s LEFT JOIN automatic_guide_refresh_status r ON r.source_id=s.id WHERE NOT EXISTS(SELECT 1 FROM automatic_guide_refresh_run WHERE id=1 AND source_id IS NOT NULL) AND s.enabled=1 AND s.playlist_ref IS NOT NULL AND s.epg_ref IS NOT NULL AND (r.next_retry_ms IS NULL OR r.next_retry_ms<=?) AND COALESCE(s.last_import_ms,0)<? ORDER BY COALESCE(r.next_retry_ms,0),COALESCE(s.last_import_ms,0),s.id COLLATE BINARY LIMIT 1", nowMs, cutoffMs).SingleOrDefault();
        if (row is null) return false;
        candidate = new((string)row["id"]!, (long)row["version"]!, (long)row["last_import_ms"]!, row["next_retry_ms"] as long?, row["last_code"] as string);
        return true;
    }

    public bool TryBegin(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs) => store.Db.Transaction(() =>
    {
        // Global CAS precedes every status write. A rejected admission never clears another owner.
        var won = store.Db.Execute("UPDATE automatic_guide_refresh_run SET source_id=?,source_version=?,actor_user_id=?,actor_auth_version=?,started_ms=?,last_code='machine-command-outcome-unknown' WHERE id=1 AND source_id IS NULL", candidate.SourceId, candidate.SourceVersion, actor.UserId, actor.AuthVersion, nowMs);
        if (won != 1) return false;
        var user = store.Db.Query("SELECT auth_version FROM users WHERE id=? COLLATE BINARY", actor.UserId).SingleOrDefault();
        var source = store.Db.Query("SELECT enabled,version,playlist_ref,epg_ref FROM sources WHERE id=? COLLATE BINARY", candidate.SourceId).SingleOrDefault();
        var refusal = user is null || user["auth_version"] is not long version || version != actor.AuthVersion ? "machine-actor-revoked"
            : source is null ? "provider-not-found"
            : (long)source["enabled"]! != 1 ? "provider-disabled"
            : (long)source["version"]! != candidate.SourceVersion ? "provider-version-changed"
            : source["playlist_ref"] is null ? "playlist-not-configured"
            : source["epg_ref"] is null ? "epg-not-configured" : null;
        if (refusal is not null)
        {
            Finish(actor, candidate, refusal, nowMs, AutomaticGuideRefreshPolicy.RetryAt(nowMs, options.IntervalHours), null);
            return false;
        }
        SetStatus(candidate.SourceId, "machine-command-outcome-unknown", nowMs, null, null, true);
        return true;
    });

    public void CompleteSuccess(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, long nowMs) => store.Db.Transaction(() => Finish(actor, candidate, "ok", nowMs, null, nowMs));
    public void CompleteFiniteFailure(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, string code, long retryAtMs, long nowMs) => store.Db.Transaction(() => Finish(actor, candidate, code, nowMs, retryAtMs, null));
    public void MarkUnknownInMemory(AutomaticGuideRefreshCandidate candidate) { } // The engine remembers.

    private void Finish(AutomaticGuideRefreshActor actor, AutomaticGuideRefreshCandidate candidate, string code, long attemptMs, long? retryMs, long? successMs)
    {
        var owner = "id=1 AND source_id=? COLLATE BINARY AND source_version=? AND actor_user_id=? COLLATE BINARY AND actor_auth_version=?";
        var exists = store.Db.Scalar<long>($"SELECT EXISTS(SELECT 1 FROM automatic_guide_refresh_run WHERE {owner})", candidate.SourceId, candidate.SourceVersion, actor.UserId, actor.AuthVersion);
        if (exists != 1) return;
        SetStatus(candidate.SourceId, code, attemptMs, retryMs, successMs, false);
        store.Db.Execute($"UPDATE automatic_guide_refresh_run SET source_id=NULL,source_version=NULL,actor_user_id=NULL,actor_auth_version=NULL,started_ms=NULL,last_code=? WHERE {owner}", code, candidate.SourceId, candidate.SourceVersion, actor.UserId, actor.AuthVersion);
    }

    private void SetStatus(string sourceId, string code, long attemptMs, long? retryMs, long? successMs, bool quarantined) => store.Db.Execute("INSERT INTO automatic_guide_refresh_status(source_id,last_attempt_ms,last_success_ms,next_retry_ms,last_code,quarantined) VALUES(?,?,?,?,?,?) ON CONFLICT(source_id) DO UPDATE SET last_attempt_ms=excluded.last_attempt_ms,last_success_ms=COALESCE(excluded.last_success_ms,automatic_guide_refresh_status.last_success_ms),next_retry_ms=excluded.next_retry_ms,last_code=excluded.last_code,quarantined=excluded.quarantined", sourceId, attemptMs, successMs, retryMs, code, quarantined ? 1 : 0);
}
