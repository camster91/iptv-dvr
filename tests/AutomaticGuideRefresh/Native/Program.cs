using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Dvr.Host;
using Microsoft.Extensions.Configuration;

var cases = new NativeAutomaticRefreshCases();
foreach (var (name, test) in cases.All())
{
    try
    {
        await test();
        Console.WriteLine(name + " PASS cleanupVerified=" + NativeAutomaticRefreshCases.LastCleanupVerified);
    }
    catch (NativeAutomaticRefreshCases.FixtureException exception)
    {
        Console.Error.WriteLine(exception.GetType().Name + " " + exception.StackTrace);
        return 1;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine(exception.GetType().Name + ": " + NativeAutomaticRefreshCases.SafeCode(exception.Message));
        return 1;
    }
}
Console.WriteLine("native automatic refresh cases: " + cases.All().Count());
return 0;

internal sealed class NativeAutomaticRefreshCases
{
    internal IEnumerable<(string Name, Func<Task> Test)> All()
    {
        yield return ("default-off-no-dispatch", DefaultOffNoDispatch);
        yield return ("enabled-success-metadata-only", EnabledSuccessMetadataOnly);
        yield return ("finite-failure-backoff-survives-worker-restart", FiniteFailureBackoffSurvivesRestart);
        yield return ("fair-selection-after-forty-fresh", FairSelectionAfterFortyFresh);
        yield return ("durable-intent-blocks-restart-dispatch", DurableIntentBlocksRestartDispatch);
        yield return ("native-update-abort-retains-unknown-intent", NativeUpdateAbortRetainsUnknownIntent);
        yield return ("native-prepare-schema-fault-retains-unknown-intent", NativePrepareSchemaFaultRetainsUnknownIntent);
        yield return ("actor-revoked-while-source-gate-held", ActorRevokedWhileSourceGateHeld);
        yield return ("source-version-race-while-source-gate-held", () => SourceVersionRaceWhileSourceGateHeld(false));
        yield return ("source-disabled-while-source-gate-held", () => SourceVersionRaceWhileSourceGateHeld(true));
        yield return ("exact-intent-owner-and-admission-cas", ExactIntentOwnerAndAdmissionCas);
        yield return ("disabled-restart-preserves-quarantine", DisabledRestartPreservesQuarantine);
        yield return ("actor-revoked-during-guide-response", ActorRevokedDuringGuideResponse);
        yield return ("manual-and-automatic-share-refresh-gate", ManualAndAutomaticShareRefreshGate);
        yield return ("guide-button-joins-active-daily-import", () => GuideButtonSharesDailyImport(true));
        yield return ("daily-tick-skips-running-guide-button", () => GuideButtonSharesDailyImport(false));
        yield return ("intake-budget-full-real-worker-refreshes-metadata", IntakeBudgetFullRealWorker);
        yield return ("held-activity-gate-blocks-worker-source-unchanged-after-release", HeldActivityGateBlocksWorker);
    }

    private static async Task DefaultOffNoDispatch()
    {
        await using var fixture = await Fixture.Create(false);
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Provider.PlaylistHits == 0 && fixture.Provider.GuideHits == 0, "default-off-dispatched");
    }

    private static async Task EnabledSuccessMetadataOnly()
    {
        await using var fixture = await Fixture.Create(true);
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Store.Db.Scalar<long>("SELECT version FROM sources WHERE id='provider'") == 2, "version-not-published");
        fixture.Reopen();
        var refresh = ReadRefreshHealth(fixture);
        Require(refresh.GetProperty("code").GetString() == "ok", "health-success-code-not-retained");
        Require(refresh.GetProperty("lastAttemptMs").GetInt64() > 0 && refresh.GetProperty("lastSuccessMs").GetInt64() > 0, "health-success-times-not-retained");
        Require(refresh.GetProperty("nextRetryMs").ValueKind == JsonValueKind.Null, "health-success-backoff-retained");
        Require(fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs") == 0 && fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings") == 0, "capture-created");
        Require(fixture.Provider.PlaylistHits == 1 && fixture.Provider.GuideHits == 1 && fixture.Provider.StreamHits == 0, "not-metadata-only");
        Require(fixture.Store.Db.Scalar<string>("SELECT last_code FROM automatic_guide_refresh_status WHERE source_id='provider'") == "ok", "success-not-persisted");
    }

    private static async Task FiniteFailureBackoffSurvivesRestart()
    {
        await using var fixture = await Fixture.Create(true, ProviderMode.HttpRejected);
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Store.Db.Scalar<string>("SELECT last_code FROM automatic_guide_refresh_status WHERE source_id='provider'") == "source-http-rejected", "finite-code-not-persisted");
        var before = fixture.Provider.PlaylistHits;
        fixture.Reopen();
        var refresh = ReadRefreshHealth(fixture);
        Require(refresh.GetProperty("code").GetString() == "source-http-rejected", "health-failure-code-not-retained");
        Require(refresh.GetProperty("lastAttemptMs").GetInt64() > 0 && refresh.GetProperty("lastSuccessMs").ValueKind == JsonValueKind.Null && refresh.GetProperty("nextRetryMs").GetInt64() > 0, "health-failure-history-not-retained");
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Provider.PlaylistHits == before, "retry-backoff-lost-on-restart");
    }

    private static async Task FairSelectionAfterFortyFresh()
    {
        await using var fixture = await Fixture.Create(true);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 0; i != 40; ++i)
            fixture.Store.Db.Execute("INSERT INTO sources(id,name,playlist_ref,epg_ref,enabled,version,last_import_ms) VALUES(?,?,?,?,1,1,?)", "fresh" + i.ToString("D2"), "fresh", fixture.PlaylistRef, fixture.GuideRef, now);
        fixture.Store.Db.Execute("UPDATE sources SET id='oldest' WHERE id='provider'");
        await fixture.NewWorker().RunOnce(CancellationToken.None);
        Require(fixture.Store.Db.Scalar<long>("SELECT version FROM sources WHERE id='oldest'") == 2, "oldest-provider-not-selected");
    }

    private static async Task DurableIntentBlocksRestartDispatch()
    {
        await using var fixture = await Fixture.Create(true);
        fixture.Store.Db.Execute("UPDATE automatic_guide_refresh_run SET source_id='provider',source_version=1,actor_user_id=?,actor_auth_version=1,started_ms=?,last_code='machine-command-outcome-unknown' WHERE id=1", fixture.Actor.UserId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        fixture.Reopen();
        var refresh = ReadRefreshHealth(fixture);
        Require(refresh.GetProperty("code").GetString() == "machine-command-outcome-unknown" && refresh.GetProperty("quarantined").GetBoolean(), "restart-marker-not-unknown");
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Provider.PlaylistHits == 0, "durable-intent-redispatched");
        // The update that broke off is only waited out, it doesn't end guide updates for good.
        fixture.Store.Db.Execute("UPDATE automatic_guide_refresh_status SET next_retry_ms=0");
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Provider.PlaylistHits == 1 && fixture.Store.Db.Scalar<long>("SELECT version FROM sources WHERE id='provider'") == 2, "guide-updates-never-resumed");
    }

    private static async Task NativePrepareSchemaFaultRetainsUnknownIntent()
    {
        await using var fixture = await Fixture.Create(true);
        using (var trace = fixture.InstallNativeTrace())
        {
            // This owned-fixture schema fault is reached by FeedIdentity.Prepare before
            // publication begins; it is a real SQLite prepare/step failure.
            fixture.Store.Db.Execute("DROP TABLE feed_identity_aliases");
            await fixture.Worker.RunOnce(CancellationToken.None);
            trace.RequireFaultThenOnlyRollback();

            // Unknown dispatches latch this worker before it can issue a retry query.
            trace.Clear();
            await fixture.Worker.RunOnce(CancellationToken.None);
            trace.RequireNoSql();
        }

        Require(fixture.Store.Db.Scalar<string>("SELECT source_id FROM automatic_guide_refresh_run WHERE id=1") == "provider", "unknown-intent-cleared");
        Require(fixture.Store.Db.Scalar<string>("SELECT last_code FROM automatic_guide_refresh_status WHERE source_id='provider'") == "machine-command-outcome-unknown", "unknown-status-lost");
        Require(fixture.Store.Db.Scalar<long>("SELECT quarantined FROM automatic_guide_refresh_status WHERE source_id='provider'") == 1, "unknown-status-not-quarantined");
        Require(fixture.Store.Db.Scalar<long>("SELECT version FROM sources WHERE id='provider'") == 1, "fault-published-source");
        Require(fixture.Provider.PlaylistHits == 1 && fixture.Provider.GuideHits == 0 && fixture.Provider.StreamHits == 0, "fault-contacted-non-playlist-endpoint");
        Require(fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs") == 0 && fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings") == 0, "fault-created-capture");

        fixture.Reopen();
        var health = ReadRefreshHealth(fixture);
        Require(health.GetProperty("code").GetString() == "machine-command-outcome-unknown" && health.GetProperty("quarantined").GetBoolean(), "reopen-unknown-not-quarantined");
        var hits = fixture.Provider.PlaylistHits;
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Provider.PlaylistHits == hits, "reopened-worker-redispatched");
    }

    private static async Task NativeUpdateAbortRetainsUnknownIntent()
    {
        await using var fixture = await Fixture.Create(true);
        fixture.Store.Db.Execute("CREATE TRIGGER source_update_abort BEFORE UPDATE OF last_import_ms ON sources WHEN NEW.id='provider' BEGIN SELECT RAISE(ABORT,'synthetic'); END");
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Store.Db.Scalar<string>("SELECT source_id FROM automatic_guide_refresh_run WHERE id=1") == "provider", "unknown-intent-cleared");
        Require(fixture.Store.Db.Scalar<string>("SELECT last_code FROM automatic_guide_refresh_status WHERE source_id='provider'") == "machine-command-outcome-unknown", "unknown-status-lost");
        var hits = fixture.Provider.PlaylistHits;
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Provider.PlaylistHits == hits, "latched-worker-redispatched");
    }

    private static async Task ActorRevokedWhileSourceGateHeld()
    {
        await using var fixture = await Fixture.Create(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        IDisposable? held = await fixture.Store.LockSourceAsync("provider", timeout.Token);
        Task? pending = null;
        try
        {
            pending = Task.Run(() => fixture.Worker.RunOnce(timeout.Token), timeout.Token);
            await WaitForPreintent(fixture, timeout.Token);
            Require(!pending.IsCompleted && fixture.Provider.PlaylistHits == 0 && fixture.Provider.GuideHits == 0, "gate-not-pending-before-revocation");
            fixture.Store.Db.Execute("UPDATE users SET auth_version=2 WHERE id=?", fixture.Actor.UserId);
        }
        finally
        {
            held?.Dispose();
            held = null;
            if (pending is not null) await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Require(fixture.Provider.PlaylistHits == 0, "revoked-actor-dispatched");
        Require(fixture.Store.Db.Scalar<string>("SELECT last_code FROM automatic_guide_refresh_status WHERE source_id='provider'") == "machine-actor-revoked", "revocation-not-retained");
    }

    private static async Task SourceVersionRaceWhileSourceGateHeld(bool disable)
    {
        await using var fixture = await Fixture.Create(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        IDisposable? held = await fixture.Store.LockSourceAsync("provider", timeout.Token);
        Task? pending = null;
        try
        {
            pending = Task.Run(() => fixture.Worker.RunOnce(timeout.Token), timeout.Token);
            await WaitForPreintent(fixture, timeout.Token);
            Require(!pending.IsCompleted && fixture.Provider.PlaylistHits == 0 && fixture.Provider.GuideHits == 0, "gate-not-pending-before-source-change");
            fixture.Store.Db.Execute("UPDATE sources SET enabled=?,version=2 WHERE id='provider'", disable ? 0 : 1);
        }
        finally
        {
            held?.Dispose();
            held = null;
            if (pending is not null) await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Require(fixture.Provider.PlaylistHits == 0, "changed-source-dispatched");
        Require(fixture.Store.Db.Scalar<string>("SELECT last_code FROM automatic_guide_refresh_status WHERE source_id='provider'") == (disable ? "provider-disabled" : "provider-version-changed"), "source-race-not-retained");
    }

    private static async Task ExactIntentOwnerAndAdmissionCas()
    {
        await using var fixture = await Fixture.Create(true);
        var actor = new AutomaticGuideRefreshActor(fixture.Actor.UserId,1);
        var candidate = new AutomaticGuideRefreshCandidate("provider",1,0,null,null);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Require(fixture.Worker.TryBegin(actor,candidate,now),"intent-owner-not-admitted");
        Require(!fixture.NewWorker().TryBegin(actor,candidate,now),"intent-cas-overwritten");
        fixture.Worker.CompleteSuccess(actor with { AuthVersion=2 },candidate,now);
        fixture.Worker.CompleteSuccess(actor,candidate with { SourceVersion=2 },now);
        fixture.Worker.CompleteSuccess(actor with { UserId="different-actor" },candidate,now);
        Require(fixture.Store.Db.Scalar<string>("SELECT source_id FROM automatic_guide_refresh_run WHERE id=1")=="provider","wrong-owner-cleared-intent");
        Require(fixture.Provider.PlaylistHits==0 && fixture.Provider.GuideHits==0,"admission-contacted-provider");
    }

    private static async Task DisabledRestartPreservesQuarantine()
    {
        await using var fixture = await Fixture.Create(true);
        fixture.Store.Db.Execute("UPDATE automatic_guide_refresh_run SET source_id='provider',source_version=1,actor_user_id=?,actor_auth_version=1 WHERE id=1",fixture.Actor.UserId);
        fixture.Configuration["Dvr:AutomaticGuideRefreshEnabled"]="false";
        fixture.Reopen();
        var health=ReadRefreshHealth(fixture);
        Require(!health.GetProperty("enabled").GetBoolean() && health.GetProperty("quarantined").GetBoolean() && health.GetProperty("code").GetString()=="machine-command-outcome-unknown","disabled-quarantine-hidden");
        await fixture.Worker.RunOnce(CancellationToken.None);
        Require(fixture.Provider.PlaylistHits==0,"disabled-quarantine-dispatched");
    }

    private static async Task ActorRevokedDuringGuideResponse()
    {
        await using var fixture = await Fixture.Create(true, ProviderMode.HoldGuide);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pending = Task.Run(() => fixture.Worker.RunOnce(timeout.Token), timeout.Token);
        try
        {
            await fixture.Provider.GuideEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Store.Db.Execute("UPDATE users SET auth_version=2 WHERE id=?", fixture.Actor.UserId);
        }
        finally
        {
            fixture.Provider.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Require(fixture.Store.Db.Scalar<long>("SELECT version FROM sources WHERE id='provider'") == 1, "revoked-guide-response-published");
        Require(fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs") == 0, "revoked-guide-response-created-jobs");
    }

    private static async Task ManualAndAutomaticShareRefreshGate()
    {
        await using var fixture = await Fixture.Create(true, ProviderMode.HoldGuide);
        var manual = fixture.Metadata.RefreshForMachineActorAsync(fixture.Actor, "provider", 1, CancellationToken.None);
        try
        {
            await fixture.Provider.GuideEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Worker.RunOnce(CancellationToken.None);
            Require(fixture.Store.Db.Scalar<string>("SELECT last_code FROM automatic_guide_refresh_status WHERE source_id='provider'") == "metadata-refresh-busy", "shared-gate-not-enforced");
        }
        finally
        {
            fixture.Provider.Release();
            await manual.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private sealed class Lifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private static async Task GuideButtonSharesDailyImport(bool dailyFirst)
    {
        await using var fixture = await Fixture.Create(true, ProviderMode.HoldGuide);
        var refresh = new GuideRefresh(fixture.Store,fixture.Metadata,new Lifetime());
        await refresh.StartAsync(default);
        var session = new SessionAuth(Guid.NewGuid().ToString("N"),fixture.Actor.UserId);
        var expiry = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        fixture.Store.Db.Execute("INSERT INTO sessions(id,user_id,token_hash,csrf_hash,idle_expires_ms,absolute_expires_ms) VALUES(?,?,?,?,?,?)",
            session.Id,session.UserId,"fixture","fixture",expiry,expiry);
        Task daily = Task.CompletedTask;
        try
        {
            if (dailyFirst) daily = Task.Run(()=>fixture.Worker.RunOnce(default));
            else refresh.Start(session);
            await fixture.Provider.GuideEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (dailyFirst) refresh.Start(session);
            else await fixture.Worker.RunOnce(default);
            Require(refresh.Read().State=="running","guide-button-not-running");
        }
        finally
        {
            fixture.Provider.Release();
            await daily.WaitAsync(TimeSpan.FromSeconds(10));
            await refresh.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Require(refresh.Read() is { State:"complete", CompletedCount:1 } &&
            fixture.Provider.PlaylistHits==1 && fixture.Provider.GuideHits==1,"duplicate-guide-network-fetch");
    }

    private static async Task IntakeBudgetFullRealWorker()
    {
        await using var fixture = await Fixture.Create(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entries = new List<IDisposable>();
        Task? pending = null;
        try
        {
            for (var i = 0; i < 16; i++)
            {
                var entry = fixture.Store.Activity.TryEnterIntake(out var refusal);
                Require(entry is not null && refusal is null, "native-intake-budget-premature-refusal");
                entries.Add(entry!);
            }
            pending = fixture.Worker.RunOnce(timeout.Token);
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Require(fixture.Store.Db.Scalar<long>("SELECT version FROM sources WHERE id='provider'") == 2, "full-intake-worker-did-not-publish");
            Require(fixture.Provider.PlaylistHits == 1 && fixture.Provider.GuideHits == 1 && fixture.Provider.StreamHits == 0, "full-intake-worker-not-metadata-only");
            Require(fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs") == 0 && fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings") == 0, "full-intake-worker-created-capture");
            Require(fixture.Store.Activity.Snapshot() == new ActivityGateSnapshot("open", 16), "full-intake-worker-scope-leaked");
        }
        finally
        {
            timeout.Cancel();
            try { if (pending is not null) await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { foreach (var entry in entries) { entry.Dispose(); entry.Dispose(); } }
        }
        Require(fixture.Store.Activity.Snapshot() == new ActivityGateSnapshot("open", 0), "native-intake-cleanup-not-zero");
    }

    private static async Task HeldActivityGateBlocksWorker()
    {
        await using var fixture = await Fixture.Create(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var before = JsonSerializer.Serialize(fixture.Store.Db.Query("SELECT * FROM sources WHERE id='provider'"));
        var hold = await fixture.Store.Activity.BeginAsync(1000, 30000, timeout.Token);
        Task? pending = null;
        try
        {
            pending = fixture.Worker.RunOnce(timeout.Token);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Require(fixture.Store.Activity.IsHeldBy(hold.Id), "worker-cleared-held-gate");
            Require(JsonSerializer.Serialize(fixture.Store.Db.Query("SELECT * FROM sources WHERE id='provider'")) == before, "held-worker-mutated-source");
            Require(fixture.Provider.PlaylistHits == 0 && fixture.Provider.GuideHits == 0 && fixture.Provider.StreamHits == 0, "held-worker-contacted-provider");
            Require(fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs") == 0 && fixture.Store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings") == 0, "held-worker-created-capture");
        }
        finally
        {
            timeout.Cancel();
            try { if (pending is not null) await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { Require(fixture.Store.Activity.Release(hold.Id), "held-worker-owner-release-failed"); }
        }
        Require(JsonSerializer.Serialize(fixture.Store.Db.Query("SELECT * FROM sources WHERE id='provider'")) == before, "released-worker-mutated-source");
        Require(fixture.Store.Activity.Snapshot() == new ActivityGateSnapshot("open", 0), "held-worker-cleanup-not-zero");
    }

    private static async Task WaitForPreintent(Fixture fixture, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var row = fixture.Store.Db.Query("SELECT source_id FROM automatic_guide_refresh_run WHERE id=1").Single();
            if (row["source_id"] is string sourceId && sourceId == "provider") return;
            await Task.Delay(10, cancellationToken);
        }
        throw new InvalidOperationException("preintent-not-written");
    }

    private static JsonElement ReadRefreshHealth(Fixture fixture)
    {
        var health = ControlReadModels.Health(fixture.Store, new StorageGate(fixture.Store), fixture.Configuration);
        return JsonSerializer.SerializeToElement(health).GetProperty("automaticGuideRefresh");
    }

    internal static bool LastCleanupVerified { get; private set; }
    internal static string SafeCode(string value) => value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? value : "native-test-failed";
    internal sealed class FixtureException : Exception
    {
        internal FixtureException(string message, Exception inner) : base(message, inner) { }
    }

    private static void Require(bool condition, string code)
    {
        if (!condition) throw new InvalidOperationException(code);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root;
        private LocalMcpControlService control;
        private readonly Dictionary<string, string?> overrides;
        internal DvrStore Store { get; private set; }
        internal LocalMcpMetadataService Metadata { get; private set; }
        internal AutomaticGuideRefreshWorker Worker { get; private set; }
        internal MachineControlActor Actor { get; }
        internal Provider Provider { get; }
        internal string PlaylistRef { get; }
        internal string GuideRef { get; }
        internal IConfiguration Configuration => configuration;
        private readonly IConfiguration configuration;

        private Fixture(string root, DvrStore store, LocalMcpMetadataService metadata, LocalMcpControlService control, AutomaticGuideRefreshWorker worker, MachineControlActor actor, Provider provider, IConfiguration configuration, string playlistRef, string guideRef, Dictionary<string, string?> overrides)
        { this.root = root; Store = store; Metadata = metadata; this.control = control; Worker = worker; Actor = actor; Provider = provider; this.configuration = configuration; PlaylistRef = playlistRef; GuideRef = guideRef; this.overrides = overrides; }

        internal void Reopen()
        {
            Metadata.Dispose();
            Store.Dispose();
            Store = new DvrStore(configuration);
            Metadata = new LocalMcpMetadataService(new CatalogImporter(Store, new SchedulingService(Store), configuration));
            control = new LocalMcpControlService(Store, new StorageGate(Store), configuration);
            Worker = new AutomaticGuideRefreshWorker(Store, Metadata, control, configuration);
        }

        internal static async Task<Fixture> Create(bool enabled, ProviderMode mode = ProviderMode.Normal)
        {
            var root = Path.Combine(Path.GetTempPath(), "dvr-native-automatic-refresh-" + Guid.NewGuid().ToString("N"));
            var overrides = new Dictionary<string, string?>();
            foreach (var name in new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT", "DVR_ALLOW_SYNTHETIC_LOOPBACK", "DVR_TEST_FAKE_SECRET_STORE", "DVR_TEST_SKIP_ACL", "DVR_TEST_FAKE_ACL" })
                overrides[name] = Environment.GetEnvironmentVariable(name);
            foreach (var name in overrides.Keys) Environment.SetEnvironmentVariable(name, null);
            Provider? provider = null;
            DvrStore? createdStore = null;
            LocalMcpMetadataService? createdMetadata = null;
            try
            {
                Directory.CreateDirectory(Path.GetTempPath());
                provider = new Provider(mode);
            var actorId = Guid.NewGuid().ToString("D");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Dvr:StateRoot"] = Path.Combine(root, "state"), ["Dvr:MediaRoot"] = Path.Combine(root, "media"),
                ["Dvr:AllowSyntheticLoopback"] = "true", ["Dvr:LocalMcpScope"] = "full",
                ["Dvr:LocalMcpActorUserId"] = actorId, ["Dvr:LocalMcpActorAuthVersion"] = "1",
                ["Dvr:AutomaticGuideRefreshEnabled"] = enabled ? "true" : "false", ["Dvr:AutomaticGuideRefreshIntervalHours"] = "6"
            }).Build();
            var store = createdStore = new DvrStore(configuration);
            store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES(?,?,?,1,?)", actorId, "native-" + actorId, "native-fixture", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var playlist = store.Secrets.PrepareDatabaseSecret("playlist-" + Guid.NewGuid().ToString("N"), provider.Uri("/playlist.m3u").AbsoluteUri);
            var guide = store.Secrets.PrepareDatabaseSecret("guide-" + Guid.NewGuid().ToString("N"), provider.Uri("/guide.xml").AbsoluteUri);
            foreach (var prepared in new[] { playlist, guide })
            {
                var cipher = Convert.FromBase64String(prepared.ProtectedBase64);
                Require(cipher.Length >= 20 && Convert.ToHexString(cipher.AsSpan(0,20)) == "01000000D08C9DDF0115D1118C7A00C04FC297EB", "prepared-secret-not-dpapi");
            }
            store.Db.Transaction(() => { store.Secrets.CommitPrepared(playlist); store.Secrets.CommitPrepared(guide); store.Db.Execute("INSERT INTO sources(id,name,playlist_ref,epg_ref,enabled,version) VALUES('provider','Native fixture',?,?,1,1)", playlist.Reference, guide.Reference); });
            var metadata = createdMetadata = new LocalMcpMetadataService(new CatalogImporter(store, new SchedulingService(store), configuration));
            var control = new LocalMcpControlService(store, new StorageGate(store), configuration);
            var worker = new AutomaticGuideRefreshWorker(store, metadata, control, configuration);
            await Task.CompletedTask;
            return new Fixture(root, store, metadata, control, worker, new MachineControlActor(actorId, 1), provider, configuration, playlist.Reference, guide.Reference, overrides);
            }
            catch (Exception exception)
            {
                if (provider is not null) { provider.Release(); await provider.DisposeAsync(); }
                createdMetadata?.Dispose();
                createdStore?.Dispose();
                if (Directory.Exists(root)) Directory.Delete(root, true);
                foreach (var pair in overrides) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
                throw new FixtureException("fixture-create-failed", exception);
            }
        }

        internal NativeSqlTrace InstallNativeTrace()
        {
            var handle = typeof(NativeSqlite).GetField("db", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(Store.Db);
            if (handle is not IntPtr native || native == IntPtr.Zero) throw new InvalidOperationException("native-trace-handle-unavailable");
            return new NativeSqlTrace(native);
        }

        internal AutomaticGuideRefreshWorker NewWorker() => new(Store, Metadata, control, configuration);
        public async ValueTask DisposeAsync()
        {
            Exception? failure = null;
            try
            {
                Provider.Release();
                await Provider.DisposeAsync();
                Metadata.Dispose();
                Store.Dispose();
                if (Directory.Exists(root)) Directory.Delete(root, true);
                LastCleanupVerified = !Directory.Exists(root);
                Require(LastCleanupVerified, "cleanup-root-present");
            }
            catch (Exception exception) { failure = exception; }
            finally
            {
                foreach (var pair in overrides) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
            if (failure is not null) throw new FixtureException("fixture-cleanup-failed", failure);
        }
    }

    private sealed class NativeSqlTrace : IDisposable
    {
        private const uint TraceStatement = 0x01;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int TraceCallback(uint mask, IntPtr context, IntPtr statement, IntPtr sql);

        private readonly IntPtr database;
        private readonly TraceCallback callback;
        private GCHandle self;
        private readonly List<string> afterFault = [];
        private bool faultSeen;
        private int statementCount;

        internal NativeSqlTrace(IntPtr database)
        {
            this.database = database;
            callback = Trace;
            self = GCHandle.Alloc(this);
            if (sqlite3_trace_v2(database, TraceStatement, callback, GCHandle.ToIntPtr(self)) != 0)
            {
                self.Free();
                throw new InvalidOperationException("native-trace-install-failed");
            }
        }

        private static int Trace(uint mask, IntPtr context, IntPtr statement, IntPtr sql)
        {
            if (mask != TraceStatement || context == IntPtr.Zero) return 0;
            try { (GCHandle.FromIntPtr(context).Target as NativeSqlTrace)?.Record(Marshal.PtrToStringUTF8(sql) ?? string.Empty); } catch { return 0; }
            return 0;
        }

        private void Record(string sql)
        {
            lock (afterFault)
            {
                statementCount++;
                if (!faultSeen && sql.Contains("SELECT * FROM channels WHERE source_id=", StringComparison.OrdinalIgnoreCase))
                {
                    faultSeen = true;
                    return;
                }
                if (faultSeen) afterFault.Add(sql.Trim());
            }
        }

        internal void RequireFaultThenOnlyRollback()
        {
            lock (afterFault)
            {
                Require(faultSeen, "native-prepare-fault-not-traced");
                Require(afterFault.All(sql => string.Equals(sql, "ROLLBACK", StringComparison.OrdinalIgnoreCase)), "native-fault-follow-on-sql");
            }
        }

        internal void Clear()
        {
            lock (afterFault)
            {
                afterFault.Clear();
                faultSeen = false;
                statementCount = 0;
            }
        }

        internal void RequireNoSql()
        {
            lock (afterFault) Require(statementCount == 0, "unknown-worker-follow-on-sql");
        }

        public void Dispose()
        {
            if (!self.IsAllocated) return;
            sqlite3_trace_v2(database, 0, null, IntPtr.Zero);
            self.Free();
            GC.KeepAlive(callback);
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_trace_v2(IntPtr db, uint mask, TraceCallback? callback, IntPtr context);
    }

    private enum ProviderMode { Normal, HttpRejected, HoldGuide }
    private sealed class Provider : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly ProviderMode mode;
        private readonly Task server;
        private readonly int port;
        private int playlist, guide, stream;
        internal TaskCompletionSource<bool> GuideEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int PlaylistHits => Volatile.Read(ref playlist); internal int GuideHits => Volatile.Read(ref guide); internal int StreamHits => Volatile.Read(ref stream);
        internal Provider(ProviderMode mode) { this.mode = mode; listener.Start(); port = ((IPEndPoint)listener.LocalEndpoint).Port; server = Serve(); }
        internal Uri Uri(string path) => new($"http://127.0.0.1:{port}{path}");
        internal void Release() => release.TrySetResult(true);
        private async Task Serve()
        {
            try { while (!stop.IsCancellationRequested) { using var client = await listener.AcceptTcpClientAsync(stop.Token); await Respond(client, stop.Token); } }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }
        private async Task Respond(TcpClient client, CancellationToken ct)
        {
            using var stream = client.GetStream(); using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            var request = await reader.ReadLineAsync(ct); while ((await reader.ReadLineAsync(ct)) is { Length: > 0 }) { }
            var path = request?.Split(' ').ElementAtOrDefault(1) ?? ""; var body = ""; var status = "200 OK";
            if (path == "/playlist.m3u") { Interlocked.Increment(ref playlist); if (mode == ProviderMode.HttpRejected) status = "503 Service Unavailable"; else body = "#EXTM3U\n#EXTINF:-1 tvg-id=\"guide\",Fixture\n" + Uri("/stream.ts") + "\n"; }
            else if (path == "/guide.xml") { Interlocked.Increment(ref guide); GuideEntered.TrySetResult(true); if (mode == ProviderMode.HoldGuide) await release.Task.WaitAsync(ct); var start = DateTimeOffset.UtcNow.AddHours(4); body = "<tv><programme channel=\"guide\" start=\"" + start.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000\" stop=\"" + start.AddMinutes(30).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000\"><title>Fixture</title></programme></tv>"; }
            else if (path == "/stream.ts") { Interlocked.Increment(ref this.stream); status = "410 Gone"; }
            else status = "404 Not Found";
            var bytes = Encoding.UTF8.GetBytes(body); var header = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: application/xml\r\nContent-Length: " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, ct); await stream.WriteAsync(bytes, ct); await stream.FlushAsync(ct);
        }
        public async ValueTask DisposeAsync() { stop.Cancel(); listener.Stop(); try { await server; } finally { stop.Dispose(); } }
    }
}
