using System.Text.Json;

namespace Dvr.Host;

internal sealed class GuideRefresh(DvrStore store, LocalMcpMetadataService metadata, IHostApplicationLifetime lifetime) : IHostedService
{
    private const string Configured = "enabled=1 AND playlist_ref IS NOT NULL AND epg_ref IS NOT NULL";
    private const string Active = """
        SELECT c.id FROM channels c JOIN sources s ON s.id=c.source_id
        JOIN temp.refresh_sources t ON t.id=s.id
        WHERE s.enabled=1 AND s.epg_ref IS NOT NULL AND s.playlist_ref IS NOT NULL
          AND c.catalog_state='active' AND c.last_seen_generation=s.catalog_generation
        """;
    internal sealed record Progress(string State, long? StartedMs, long? FinishedMs, long? LastImportMs,
        int SourceCount, int CompletedCount, int FailedCount, long ActiveChannels, long? PreviousChannels,
        string? ErrorCode, long? AddedChannels = null, long? RemovedChannels = null);
    private sealed record Source(string Id, long Version, long Generation);
    private readonly object gate = new();
    private Progress status = new("idle",null,null,null,0,0,0,0,null,null);
    private Task running = Task.CompletedTask;
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public Task StartAsync(CancellationToken ct)
    {
        store.Db.Execute("""
            CREATE TABLE IF NOT EXISTS manual_guide_refresh(id INTEGER PRIMARY KEY CHECK(id=1),payload TEXT NOT NULL);
            CREATE TEMP TABLE refresh_sources(id TEXT PRIMARY KEY);
            CREATE TEMP TABLE refresh_before(id TEXT PRIMARY KEY);
            """);
        var saved = store.Db.Scalar<string>("SELECT payload FROM manual_guide_refresh WHERE id=1");
        if (saved is not null) status = JsonSerializer.Deserialize<Progress>(saved) ?? status;
        if (status.State == "running")
            Save(status with {State="failed",FinishedMs=Now(),ErrorCode="guide-refresh-interrupted"});
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) { lock (gate) return running.WaitAsync(ct); }

    private void Save(Progress update)
    {
        store.Db.Execute("INSERT INTO manual_guide_refresh(id,payload) VALUES(1,?) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload",
            JsonSerializer.Serialize(update));
        status = update;
    }

    internal Progress Read()
    {
        lock (gate)
        {
            if (status.State == "running") return status;
            return store.Db.Read(() =>
            {
                var sources = store.Db.Query($"SELECT COUNT(*) AS count,MAX(last_import_ms) AS last FROM sources WHERE {Configured}").Single();
                var last = sources["last"] as long?;
                // A daily or Settings import may have happened since the last button press.
                if (status.State != "idle" && last == status.LastImportMs) return status;
                var count = store.Db.Scalar<long>("""
                    SELECT COUNT(*) FROM channels c JOIN sources s ON s.id=c.source_id
                    WHERE s.enabled=1 AND s.playlist_ref IS NOT NULL AND s.epg_ref IS NOT NULL
                      AND c.catalog_state='active' AND c.last_seen_generation=s.catalog_generation
                    """);
                return new Progress("idle",null,null,last,checked((int)(long)sources["count"]!),0,0,count,null,null);
            });
        }
    }

    internal Progress Start(SessionAuth session)
    {
        lock (gate)
        {
            if (status.State == "running") return status;
            // A failed save is undone by the database. Only while that isn't finished is there reason to wait.
            if (store.Db.IsInTransaction)
                throw new FindException(409,"guide-refresh-outcome-unknown");
            var requested = System.Diagnostics.Stopwatch.GetTimestamp();
            var previous = status;
            var admission = store.Activity.TryEnter(out var refusal) ?? throw new FindException(refusal!.Status,refusal.Code);
            try
            {
                var (actor, sources) = store.Db.Transaction(() =>
                {
                    var auth = store.Db.Scalar<long>("SELECT auth_version FROM users WHERE id=?",session.UserId);
                    var targets = store.Db.Query($"SELECT id,version,catalog_generation FROM sources WHERE {Configured} ORDER BY id")
                        .Select(row=>new Source((string)row["id"]!, (long)row["version"]!, (long)row["catalog_generation"]!)).ToArray();
                    if (targets.Length==0) throw new FindException(409,"no-refreshable-sources");
                    store.Db.Execute("DELETE FROM temp.refresh_sources; DELETE FROM temp.refresh_before");
                    store.Db.Execute($"INSERT INTO temp.refresh_sources SELECT id FROM sources WHERE {Configured}");
                    store.Db.Execute("INSERT INTO temp.refresh_before " + Active);
                    var count = store.Db.Scalar<long>("SELECT COUNT(*) FROM temp.refresh_before");
                    var last = store.Db.Query($"SELECT MAX(last_import_ms) AS last FROM sources WHERE {Configured}").Single()["last"] as long?;
                    Save(new("running",Now(),null,last,targets.Length,0,0,count,count,null));
                    return (new MachineControlActor(session.UserId,auth),targets);
                });
                running = Task.Run(() => Run(actor,session.Id,sources,admission,requested));
                return status;
            }
            catch { status=previous; admission.Dispose(); throw; }
        }
    }

    private async Task Run(MachineControlActor actor, string session, Source[] sources, IDisposable admission, long requested)
    {
        using (admission)
        {
            var ct = lifetime.ApplicationStopping;
            bool acquired = false;
            try
            {
                await metadata.ScheduleSlot.WaitAsync(ct);
                acquired = true;
                AutomaticGuideRefreshWorker.Settle(store, Now());
                foreach (var source in sources)
                {
                    ct.ThrowIfCancellationRequested();
                    string? error = null;
                    try
                    {
                        if (metadata.OverlappingFailure(source.Id,requested) is { } overlapping)
                        {
                            if (overlapping=="machine-command-outcome-unknown") throw new LibraryCommandOutcomeUnknown();
                            throw new LocalMcpMetadataException(409,overlapping);
                        }
                        var prior = store.Db.Query("""
                            SELECT s.enabled,s.version,s.catalog_generation,a.last_code,a.last_attempt_ms,
                              EXISTS(SELECT 1 FROM automatic_guide_refresh_run r WHERE r.source_id=s.id) AS unresolved
                            FROM sources s LEFT JOIN automatic_guide_refresh_status a ON a.source_id=s.id WHERE s.id=?
                            """,source.Id).SingleOrDefault();
                        if (prior is null) throw new LibraryCommandRefusal(404,"provider-not-found");
                        if ((long)prior["unresolved"]! != 0) throw new LibraryCommandOutcomeUnknown();
                        bool alreadyImported = (long)prior["enabled"]! == 1 && (long)prior["version"]! == source.Version+1 &&
                            (long)prior["catalog_generation"]! == source.Generation+1;
                        if (!alreadyImported)
                        {
                            if (prior["last_attempt_ms"] is long at && at >= status.StartedMs && prior["last_code"] is string code && code != "ok")
                                throw new LocalMcpMetadataException(409,code);
                            await metadata.RefreshForSessionAsync(actor,session,source.Id,source.Version,ct);
                        }
                    }
                    catch (LibraryCommandRefusal ex) { error=ex.Code; }
                    catch (LocalMcpMetadataException ex) { error=ex.Code; }
                    lock (gate) Save(status with { CompletedCount=status.CompletedCount+(error is null?1:0),
                        FailedCount=status.FailedCount+(error is null?0:1),ErrorCode=status.ErrorCode ?? error });
                }
                lock (gate) store.Db.Transaction(() =>
                {
                    var delta = store.Db.Query("WITH active AS ("+Active+"""
                        ) SELECT (SELECT COUNT(*) FROM active) AS total,
                          (SELECT COUNT(*) FROM active a WHERE NOT EXISTS(SELECT 1 FROM temp.refresh_before b WHERE b.id=a.id)) AS added
                        """).Single();
                    var total = (long)delta["total"]!;
                    var added = (long)delta["added"]!;
                    var last = store.Db.Query($"SELECT MAX(last_import_ms) AS last FROM sources WHERE {Configured}").Single()["last"] as long?;
                    Save(status with { State=status.FailedCount==0?"complete":status.CompletedCount==0?"failed":"partial",
                        FinishedMs=Now(),LastImportMs=last,ActiveChannels=total,AddedChannels=added,
                        RemovedChannels=status.PreviousChannels+added-total });
                    return true;
                });
            }
            catch (Exception ex)
            {
                lock (gate)
                {
                    var terminal = status with { State="failed", FinishedMs=Now(),
                        ErrorCode=ex is OperationCanceledException?"guide-refresh-interrupted":"machine-command-outcome-unknown" };
                    // Ambiguous native outcomes must not cause another SQL operation.
                    status=terminal;
                }
            }
            finally { if (acquired) metadata.ScheduleSlot.Release(); }
        }
    }

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/guide/refresh",(HttpContext ctx,GuideRefresh refresh) =>
        {
            ctx.Response.Headers.CacheControl="no-store";
            return Results.Ok(refresh.Read());
        });
        api.MapPost("/guide/refresh",(HttpContext ctx,GuideRefresh refresh) =>
        {
            ctx.Response.Headers.CacheControl="no-store";
            try { return Results.Json(refresh.Start((SessionAuth)ctx.Items[typeof(SessionAuth)]!),statusCode:202); }
            catch (FindException ex) { return Results.Json(new {code=ex.Code},statusCode:ex.Status); }
        });
    }
}
