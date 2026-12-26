using System.Text.RegularExpressions;
using Dvr.Core;

namespace Dvr.Host;

internal sealed class DvrStore : IDisposable
{
    private readonly Semaphore? instanceSemaphore;
    private readonly FileStream stateLock;
    private readonly object bootstrapGate = new();
    private readonly Dictionary<string, SemaphoreSlim> sourceGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> streamGates = new(StringComparer.Ordinal);
    private bool ownsInstanceSemaphore;
    private static readonly Regex FeedPresentationSuffix = new(
        @"(?:\s+(?:UHD|FHD|HD|SD|4K|720P|1080P|2160P|\([AH]\)))+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public NativeSqlite Db { get; }
    public ActivityAdmission Activity { get; } = new();
    public SecretStore Secrets { get; }
    public string StateRoot { get; }
    public string MediaRoot { get; }
    public long? CaptureQuotaCap { get; }
    internal string? NewCaptureSpool { get; }
    internal long SpoolLimit { get; }
    internal long? ArchiveVolumeCap { get; }
    internal bool PlexExportConfigured { get; }
    // A backup was put back and the recordings folder hasn't been looked through since.
    internal volatile bool LookThrough;
    internal DateTime Opened { get; } = DateTime.UtcNow;
    public string BootstrapFile => Path.Combine(StateRoot, "setup-capability.txt");

    public DvrStore(IConfiguration config)
    {
        PlexExportConfigured = !string.IsNullOrWhiteSpace(config["Dvr:PlexExportRoot"]);
        StateRoot = Path.GetFullPath(AppSettings.FromEnvironment("DVR_STATE_ROOT") ?? config["Dvr:StateRoot"] ?? "data");
        MediaRoot = Path.GetFullPath(AppSettings.FromEnvironment("DVR_MEDIA_ROOT") ?? config["Dvr:MediaRoot"] ?? AppSettings.DefaultMediaRoot(StateRoot));
        NewCaptureSpool = config["Dvr:CaptureSpoolRoot"] is { Length: > 0 } spool ? spool : null;
        SpoolLimit = config.GetValue<long?>("Dvr:CaptureSpoolQuotaBytes") ?? 100L * 1024 * 1024 * 1024;
        if (NewCaptureSpool is not null) ArchiveVolumeCap = config.GetValue<long?>("Dvr:SegmentArchiveQuotaBytes") ?? 512L * 1024 * 1024 * 1024;
        if (NewCaptureSpool is null && !string.IsNullOrWhiteSpace(config["Dvr:SegmentArchiveRoot"]))
            CaptureQuotaCap = config.GetValue<long?>("Dvr:CaptureSpoolQuotaBytes") ?? 100L * 1024 * 1024 * 1024;
        Directory.CreateDirectory(StateRoot);
        AclGuard.EnsureCurrentUserOnly(StateRoot);
        try { stateLock = new FileStream(Path.Combine(StateRoot, ".host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough); }
        catch (IOException ex) { throw new InvalidOperationException("state-root-already-owned", ex); }
        // Named semaphores exist only on Windows. The locked file above is enough by itself elsewhere.
        if (OperatingSystem.IsWindows())
        {
            var stateToken = SecretHash.Token(StateRoot.ToUpperInvariant())[..24];
            instanceSemaphore = new Semaphore(1, 1, @"Local\IPTVDVR-" + stateToken);
            ownsInstanceSemaphore = instanceSemaphore.WaitOne(0);
            if (!ownsInstanceSemaphore) { instanceSemaphore.Dispose(); throw new InvalidOperationException("state-root-already-owned"); }
        }
        TidyFolder.ClearWork(StateRoot);
        OwnBackups.Swap(StateRoot);
        try
        {
            DamagedDatabase.ReplaceUnreadable(StateRoot);
            BeforeUpdate.Copy(StateRoot);
            var path = Path.Combine(StateRoot, "dvr.sqlite3");
            try { Db = new NativeSqlite(path); Migrate(); }
            catch (NativeSqliteException ex) when (ex.Damaged)
            {
                Db?.Dispose();
                if (!DamagedDatabase.ReplaceNow(StateRoot)) throw;
                Db = new NativeSqlite(path); Migrate();
            }
        }
        catch
        {
            Db?.Dispose(); stateLock.Dispose();
            if (ownsInstanceSemaphore) { ownsInstanceSemaphore = false; instanceSemaphore!.Release(); instanceSemaphore.Dispose(); }
            throw;
        }
        SegmentArchive.Initialize(Db);
        Db.Execute("CREATE TABLE IF NOT EXISTS capture_spools(recording_id TEXT PRIMARY KEY,path TEXT NOT NULL,volume TEXT NOT NULL,file_id TEXT NOT NULL,quota INTEGER NOT NULL)");
        Secrets = new SecretStore(Path.Combine(StateRoot, "secrets"), Db);
        LookThrough = Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM own_backups WHERE look_through=1)") == 1;
        OwnBackups.LookThrough(this);
        if (!config.GetValue<bool>("Dvr:CloudflareOnly")) EnsureBootstrap();
    }

    private void Migrate()
    {
        CatalogMigration.CheckCompatibility(Db);
        Db.Execute("""
        CREATE TABLE IF NOT EXISTS setup_state(id INTEGER PRIMARY KEY CHECK(id=1), complete INTEGER NOT NULL, capability_hash TEXT, expires_ms INTEGER);
        CREATE TABLE IF NOT EXISTS users(id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE, password_hash TEXT NOT NULL, auth_version INTEGER NOT NULL DEFAULT 1, created_ms INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS sessions(id TEXT PRIMARY KEY, token_hash TEXT NOT NULL UNIQUE, user_id TEXT NOT NULL, csrf_hash TEXT NOT NULL, idle_expires_ms INTEGER NOT NULL, absolute_expires_ms INTEGER NOT NULL, revoked_ms INTEGER);
        CREATE TABLE IF NOT EXISTS api_credentials(
          id TEXT PRIMARY KEY COLLATE BINARY CHECK(length(id)=32),
          name TEXT NOT NULL CHECK(length(name) BETWEEN 1 AND 100),
          actor_user_id TEXT NOT NULL COLLATE BINARY,
          actor_auth_version INTEGER NOT NULL CHECK(actor_auth_version>0),
          scope TEXT NOT NULL CHECK(scope='read'),
          protected_key TEXT NOT NULL CHECK(length(protected_key) BETWEEN 1 AND 24000),
          created_ms INTEGER NOT NULL,
          revoked_ms INTEGER);
        CREATE INDEX IF NOT EXISTS api_credentials_actor ON api_credentials(actor_user_id COLLATE BINARY,created_ms);
        CREATE TABLE IF NOT EXISTS sources(id TEXT PRIMARY KEY, name TEXT NOT NULL, playlist_ref TEXT, epg_ref TEXT, enabled INTEGER NOT NULL DEFAULT 0, version INTEGER NOT NULL DEFAULT 1, last_import_ms INTEGER);
        CREATE TABLE IF NOT EXISTS channels(id TEXT PRIMARY KEY, source_id TEXT NOT NULL, source_key TEXT NOT NULL, guide_key TEXT, name TEXT NOT NULL, stream_ref TEXT NOT NULL, enabled INTEGER NOT NULL DEFAULT 0, version INTEGER NOT NULL DEFAULT 1, UNIQUE(source_id,source_key));
        CREATE TABLE IF NOT EXISTS stream_secrets(reference TEXT PRIMARY KEY, protected_base64 TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS channels_source_guide ON channels(source_id,guide_key);
        CREATE INDEX IF NOT EXISTS channels_stream_ref ON channels(stream_ref);
        CREATE TABLE IF NOT EXISTS programmes(id TEXT PRIMARY KEY, channel_id TEXT NOT NULL, title TEXT NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL, episode_key TEXT, identity TEXT NOT NULL, category TEXT NOT NULL, UNIQUE(channel_id,start_ms,end_ms,title));
        CREATE TABLE IF NOT EXISTS settings(id INTEGER PRIMARY KEY CHECK(id=1), reserve_bytes INTEGER, quota_bytes INTEGER, storage_approved INTEGER NOT NULL DEFAULT 0, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE IF NOT EXISTS jobs(id TEXT PRIMARY KEY, channel_id TEXT NOT NULL, programme_id TEXT, title TEXT NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL, state TEXT NOT NULL, reason TEXT, recording_id TEXT NOT NULL, version INTEGER NOT NULL DEFAULT 1, created_ms INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS series_rules(id TEXT PRIMARY KEY, channel_id TEXT NOT NULL, title TEXT NOT NULL, enabled INTEGER NOT NULL DEFAULT 1, pre_padding_seconds INTEGER NOT NULL, post_padding_seconds INTEGER NOT NULL, created_ms INTEGER NOT NULL, version INTEGER NOT NULL DEFAULT 1, UNIQUE(channel_id,title));
        CREATE TABLE IF NOT EXISTS recordings(id TEXT PRIMARY KEY, job_id TEXT NOT NULL UNIQUE, title TEXT NOT NULL, status TEXT NOT NULL, started_ms INTEGER, finished_ms INTEGER, keep_flag INTEGER NOT NULL DEFAULT 0, gap_count INTEGER NOT NULL DEFAULT 0, has_media INTEGER NOT NULL DEFAULT 0, published_path TEXT, version INTEGER NOT NULL DEFAULT 1, deletion_state TEXT NOT NULL DEFAULT 'none');
        CREATE TABLE IF NOT EXISTS ingest_leases(id TEXT PRIMARY KEY, job_id TEXT NOT NULL, fence INTEGER NOT NULL UNIQUE, state TEXT NOT NULL, acquired_ms INTEGER NOT NULL, local_closed_ms INTEGER, released_ms INTEGER);
        CREATE TABLE IF NOT EXISTS gaps(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER, precision TEXT NOT NULL, cause TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS playback_leases(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL, session_id TEXT NOT NULL, expires_ms INTEGER NOT NULL, ended_ms INTEGER);
        CREATE TABLE IF NOT EXISTS machine_playback_leases(
          id TEXT PRIMARY KEY COLLATE BINARY,
          recording_id TEXT NOT NULL COLLATE BINARY,
          owner_id TEXT NOT NULL COLLATE BINARY,
          actor_user_id TEXT NOT NULL COLLATE BINARY,
          actor_auth_version INTEGER NOT NULL CHECK(actor_auth_version>0),
          expires_ms INTEGER NOT NULL,
          ended_ms INTEGER);
        CREATE INDEX IF NOT EXISTS machine_playback_leases_expiry ON machine_playback_leases(expires_ms) WHERE ended_ms IS NULL;
        CREATE INDEX IF NOT EXISTS machine_playback_leases_recording ON machine_playback_leases(recording_id COLLATE BINARY,expires_ms) WHERE ended_ms IS NULL;
        CREATE TABLE IF NOT EXISTS recording_segments(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL, epoch INTEGER NOT NULL, ordinal INTEGER NOT NULL, relative_path TEXT NOT NULL, duration_seconds REAL NOT NULL, sealed_ms INTEGER NOT NULL, byte_length INTEGER NOT NULL, UNIQUE(recording_id,epoch,ordinal), UNIQUE(recording_id,relative_path));
        CREATE TABLE IF NOT EXISTS recording_content_reviews(recording_id TEXT PRIMARY KEY,reason TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS recording_epochs(recording_id TEXT NOT NULL, epoch INTEGER NOT NULL, directory_name TEXT NOT NULL, started_ms INTEGER NOT NULL, ended_ms INTEGER, reason TEXT NOT NULL, PRIMARY KEY(recording_id,epoch), UNIQUE(recording_id,directory_name));
        CREATE TABLE IF NOT EXISTS finalization_outputs(recording_id TEXT PRIMARY KEY,staging_relative_path TEXT NOT NULL,final_relative_path TEXT,state TEXT NOT NULL,file_volume TEXT,file_id TEXT,byte_length INTEGER,created_ms INTEGER NOT NULL,updated_ms INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS commercial_exports(recording_id TEXT PRIMARY KEY,state TEXT NOT NULL,relative_path TEXT,staging_path TEXT,file_volume TEXT,file_id TEXT,byte_length INTEGER);
        CREATE TABLE IF NOT EXISTS series_episode_claims(rule_id TEXT NOT NULL, episode_key TEXT NOT NULL, programme_id TEXT NOT NULL, job_id TEXT, disposition TEXT NOT NULL, reason TEXT, created_ms INTEGER NOT NULL, PRIMARY KEY(rule_id,episode_key));
        CREATE TABLE IF NOT EXISTS auth_attempts(scope TEXT NOT NULL, bucket_ms INTEGER NOT NULL, failures INTEGER NOT NULL, blocked_until_ms INTEGER, PRIMARY KEY(scope,bucket_ms));
        CREATE TABLE IF NOT EXISTS automatic_guide_refresh_status(source_id TEXT PRIMARY KEY,last_attempt_ms INTEGER,last_success_ms INTEGER,next_retry_ms INTEGER,last_code TEXT NOT NULL,quarantined INTEGER NOT NULL DEFAULT 0 CHECK(quarantined IN (0,1)));
        CREATE TABLE IF NOT EXISTS automatic_guide_refresh_run(id INTEGER PRIMARY KEY CHECK(id=1),source_id TEXT,source_version INTEGER,actor_user_id TEXT,actor_auth_version INTEGER,started_ms INTEGER,last_code TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS automatic_guide_refresh_status_attempt ON automatic_guide_refresh_status(last_attempt_ms DESC,source_id COLLATE BINARY);
        INSERT OR IGNORE INTO automatic_guide_refresh_run(id,last_code) VALUES(1,'automatic-refresh-not-due');
        INSERT OR IGNORE INTO settings(id,storage_approved,version) VALUES(1,0,1);
        """);
        TryMigrate("ALTER TABLE settings ADD COLUMN retention_enabled INTEGER NOT NULL DEFAULT 0");
        TryMigrate("ALTER TABLE settings ADD COLUMN root_volume TEXT");
        TryMigrate("ALTER TABLE settings ADD COLUMN root_file_id TEXT");
        TryMigrate("ALTER TABLE sources ADD COLUMN last_import_error TEXT");
        TryMigrate("ALTER TABLE ingest_leases ADD COLUMN owner_pid INTEGER");
        TryMigrate("ALTER TABLE ingest_leases ADD COLUMN owner_started_ms INTEGER");
        TryMigrate("ALTER TABLE ingest_leases ADD COLUMN child_pid INTEGER");
        TryMigrate("ALTER TABLE ingest_leases ADD COLUMN child_started_ms INTEGER");
        TryMigrate("ALTER TABLE ingest_leases ADD COLUMN worker_state TEXT NOT NULL DEFAULT 'none'");
        TryMigrate("ALTER TABLE ingest_leases ADD COLUMN child_path TEXT");
        TryMigrate("ALTER TABLE ingest_leases ADD COLUMN worker_phase TEXT NOT NULL DEFAULT 'legacy'");
        TryMigrate("ALTER TABLE ingest_leases ADD COLUMN worker_generation INTEGER NOT NULL DEFAULT 0");
        TryMigrate("ALTER TABLE recordings ADD COLUMN coverage_uncertain INTEGER NOT NULL DEFAULT 0");
        TryMigrate("ALTER TABLE recordings ADD COLUMN published_volume TEXT");
        TryMigrate("ALTER TABLE recordings ADD COLUMN published_file_id TEXT");
        TryMigrate("ALTER TABLE recording_segments ADD COLUMN file_volume TEXT");
        TryMigrate("ALTER TABLE recording_segments ADD COLUMN file_id TEXT");
        TryMigrate("ALTER TABLE recording_epochs ADD COLUMN capture_channel_id TEXT");
        TryMigrate("ALTER TABLE channels ADD COLUMN suggested_guide_key TEXT");
        TryMigrate("ALTER TABLE channels ADD COLUMN guide_override_state TEXT NOT NULL DEFAULT 'provider'");
        TryMigrate("ALTER TABLE recordings ADD COLUMN capture_phase TEXT NOT NULL DEFAULT 'scheduled'");
        TryMigrate("ALTER TABLE commercial_exports ADD COLUMN attempt_version INTEGER NOT NULL DEFAULT 0");
        TryMigrate("ALTER TABLE commercial_exports ADD COLUMN marked INTEGER NOT NULL DEFAULT 0");
        TryMigrate("ALTER TABLE commercial_exports ADD COLUMN doubt TEXT"); // why the ads were only marked: too-much or too-little
        TryMigrate("ALTER TABLE commercial_exports ADD COLUMN play_tested INTEGER NOT NULL DEFAULT 0"); // 1 plays, -1 does not, 0 not looked at yet
        TryMigrate("CREATE UNIQUE INDEX IF NOT EXISTS one_job_per_programme ON jobs(programme_id) WHERE programme_id IS NOT NULL");
        // Single-ingest installs keep the database guard; with several slots the recorder
        // and admission checks bound unreleased leases to IngestPolicy.Max instead.
        // After a crash two leases can still be open; the guard then waits for a later start.
        if (IngestPolicy.Max > 1 || Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IN ('active','draining','quarantine','lost')") > 1)
            Db.Execute("DROP INDEX IF EXISTS one_unreleased");
        else Db.Execute("CREATE UNIQUE INDEX IF NOT EXISTS one_unreleased ON ingest_leases((1)) WHERE state IN ('active','draining','quarantine','lost')");
        CatalogMigration.Apply(Db);
        GuideMatch.Initialize(Db);
        StreamBoard.Initialize(Db);
        PlexChannels.Initialize(Db);
        GuideCollisionGuard.Initialize(Db);
        SeriesWatch.Initialize(this);
        FeedIdentity.EnableUntouchedImports(Db);
        RecordingListPages.CreateIndexes(Db);
        FeedCaptureHistory.Initialize(this);
        PreRollFeedCheck.Initialize(Db);
        PlexEpisodeIndex.Initialize(Db);
        SmartPadding.Initialize(Db);
        FeedRetest.Initialize(Db);
        FeedQuality.Initialize(Db);
        FeedScan.Initialize(Db);
        WeeklyHealthNote.Initialize(Db); DailyLine.Migrate(this);
        CleanupCandidates.Initialize(Db);
        ChannelLogos.Initialize(Db);
        Helpers.Initialize(Db);
        HealthWarnings.Initialize(Db);
        ProviderWatch.Initialize(Db);
        BookingMoves.Initialize(Db);
        BackupGuides.Initialize(Db);
        BackupProvider.Initialize(Db);
        CommercialHistory.Initialize(Db);
        CommercialTuning.Initialize(Db); CommercialTuning.Migrate(this); KnownAdverts.Initialize(Db); CommercialWays.Initialize(Db);
        OwnBackups.Initialize(Db);
        ShowClock.Initialize(Db);
        ShowCheck.Initialize(Db); PlayTest.Migrate(this);
        Redo.Initialize(Db);
        Alerts.Initialize(Db);
        RecordingTimes.Initialize(Db);
        RecordingJoin.Initialize(Db);
        PlexExportWorker.InitializeSwaps(Db);
        SonarrLink.Initialize(Db);
        NightlyCare.Initialize(Db);
        Db.Execute("""
            CREATE TABLE IF NOT EXISTS guide_feed_preferences(
              guide_id TEXT PRIMARY KEY,channel_id TEXT,version INTEGER NOT NULL CHECK(version>0))
            """);
        Db.Execute("""
            CREATE TABLE IF NOT EXISTS guide_favorites(
              user_id TEXT NOT NULL,
              guide_id TEXT NOT NULL,
              is_favorite INTEGER NOT NULL CHECK(is_favorite IN (0,1)),
              version INTEGER NOT NULL CHECK(version>0),
              PRIMARY KEY(user_id,guide_id));
            """);
    }

    internal void TryMigrate(string sql)
    {
        try { Db.Execute(sql); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
    }

    private void EnsureBootstrap()
    {
        var existing = Db.Query("SELECT complete,expires_ms FROM setup_state WHERE id=1").SingleOrDefault();
        if (existing is not null && (long)existing["complete"]! == 1) return;
        if (existing is not null && existing["expires_ms"] is long expiry && expiry > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() && File.Exists(BootstrapFile))
        {
            var token = File.ReadAllText(BootstrapFile).Trim();
            var expected = Db.Scalar<string>("SELECT capability_hash FROM setup_state WHERE id=1");
            if (expected is not null && SecretHash.Token(token) == expected) return;
        }
        RenewBootstrap();
    }

    public void RenewBootstrap()
    {
        lock (bootstrapGate)
        {
            if (!SetupRequired && Db.Scalar<long>("SELECT COUNT(*) FROM setup_state") > 0) throw new InvalidOperationException("setup-complete");
            var token = SecretHash.NewToken(); var expires = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds();
            var temp = BootstrapFile + "." + Guid.NewGuid().ToString("N") + ".new";
            File.WriteAllText(temp, token + Environment.NewLine);
            try
            {
                Db.Execute("INSERT INTO setup_state(id,complete,capability_hash,expires_ms) VALUES(1,0,?,?) ON CONFLICT(id) DO UPDATE SET capability_hash=excluded.capability_hash,expires_ms=excluded.expires_ms WHERE complete=0", SecretHash.Token(token), expires);
                File.Move(temp, BootstrapFile, true); File.SetAttributes(BootstrapFile, FileAttributes.Hidden);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    public bool CompleteSetup(string capability, Action createUser)
    {
        lock (bootstrapGate) return Db.Transaction(() =>
        {
            var row = Db.Query("SELECT complete,capability_hash,expires_ms FROM setup_state WHERE id=1").Single();
            if ((long)row["complete"]! != 0 || row["capability_hash"] is not string hash || row["expires_ms"] is not long expiry || expiry < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() || hash != SecretHash.Token(capability)) return false;
            createUser(); Db.Execute("UPDATE setup_state SET complete=1,capability_hash=NULL,expires_ms=NULL WHERE id=1 AND complete=0");
            return true;
        });
    }

    // For anything that changes a provider or its channels.
    public async Task<IDisposable> LockSourceAsync(string sourceId, CancellationToken ct)
    {
        var change = await LockSourceForUpdateAsync(sourceId, ct);
        try { return new BothLeases(await LockStreamsAsync(sourceId, ct), change); }
        catch { change.Dispose(); throw; }
    }

    // A guide can take minutes to come in. Other changes wait for that, but a recording that is about to start or a
    // channel someone turns on can't: the update takes LockStreamsAsync only while it saves what it read.
    internal Task<IDisposable> LockSourceForUpdateAsync(string sourceId, CancellationToken ct) => EnterAsync(sourceGates, sourceId, ct);

    // Always taken after the lock above, never before it.
    internal Task<IDisposable> LockStreamsAsync(string sourceId, CancellationToken ct) => EnterAsync(streamGates, sourceId, ct);

    private static async Task<IDisposable> EnterAsync(Dictionary<string, SemaphoreSlim> gates, string sourceId, CancellationToken ct)
    {
        SemaphoreSlim gate; lock (gates) { if (!gates.TryGetValue(sourceId, out gate!)) gates[sourceId] = gate = new(1, 1); }
        await gate.WaitAsync(ct); return new GateLease(gate);
    }

    public async Task<string> SnapshotChannelStreamAsync(string channelId, CancellationToken ct, string? programmeId = null, bool lastKnown = false)
    {
        var sourceId=Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?",channelId)??throw new InvalidOperationException("channel-disabled");
        using var streamLock=await LockStreamsAsync(sourceId,ct);
        if (Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM guide_mapping_conflicts WHERE channel_id=?)",channelId)==1)
            throw new InvalidOperationException("provider-guide-station-mismatch");
        // The channel is gone from the provider's list. Its link often still works, so it is worth a try as long as the
        // owner didn't switch it off and the guide doesn't say something else is on.
        if (lastKnown)
            return Secrets.Get(Db.Scalar<string>("""
                SELECT c.stream_ref FROM channels c JOIN sources s ON s.id=c.source_id JOIN programmes p ON p.channel_id=c.id JOIN guide_airings a ON a.id=p.airing_id
                WHERE p.id=? AND c.id=? AND s.enabled=1 AND c.enabled=1 AND c.catalog_state='orphan' AND c.guide_override_state<>'cleared' AND (a.current=1 AND a.start_ms=p.start_ms AND a.end_ms=p.end_ms OR
                """ + " " + DroppedFromGuide + ")",programmeId,channelId) ?? throw new InvalidOperationException("programme-channel-unavailable"));
        // A guide import or manual split can happen after admission. Resolve the
        // booked airing again under the same lock as its stream snapshot.
        if (programmeId is not null && Db.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM programmes p WHERE p.id=? AND p.channel_id=?
              AND (p.airing_id IS NULL OR EXISTS(
                SELECT 1 FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id
                JOIN sources s ON s.id=g.source_id JOIN guide_eligible_channels c ON c.source_id=s.id AND c.id=p.channel_id
                WHERE a.id=p.airing_id AND s.enabled=1 AND c.last_seen_generation=s.catalog_generation
                  AND (a.current=1 AND p.projection_state='current' AND a.generation=s.catalog_generation AND g.generation=s.catalog_generation
                    AND a.start_ms=p.start_ms AND a.end_ms=p.end_ms OR
            """ + " " + DroppedFromGuide + """
            )
                  AND c.guide_key=g.guide_key AND c.guide_override_state<>'cleared'
                  AND (c.guide_override_state='provider' OR c.suggested_guide_key=g.guide_key))))
            """,programmeId,channelId)!=1) throw new InvalidOperationException("programme-channel-unavailable");
        var streamRef=Db.Scalar<string>("SELECT stream_ref FROM guide_eligible_channels WHERE id=? AND source_id=? AND enabled=1 AND catalog_state='active'",channelId,sourceId)??throw new InvalidOperationException("channel-disabled");
        var barrier=string.Equals(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"),"true",StringComparison.OrdinalIgnoreCase)
            ?Environment.GetEnvironmentVariable("DVR_TEST_SOURCE_SNAPSHOT_BARRIER"):null;
        if(!string.IsNullOrWhiteSpace(barrier))
        {
            Directory.CreateDirectory(barrier);var entered=Path.Combine(barrier,"entered");var release=Path.Combine(barrier,"release");File.WriteAllText(entered,streamRef);
            while(!File.Exists(release)){ct.ThrowIfCancellationRequested();await Task.Delay(20,ct);}
        }
        return Secrets.Get(streamRef);
    }

    // Guides have holes. When the newest one no longer lists the booked show, the booking still stands, unless other
    // shows now fill most of its time. Another name for the same show doesn't count, nor do neighbours that run into it.
    private const string DroppedFromGuide = """
        a.current=0 AND a.start_ms=p.start_ms AND a.end_ms=p.end_ms AND COALESCE((
          SELECT MAX(dvr_same_show(o.title,p.title))=1 OR 10*SUM(MIN(o.end_ms,p.end_ms)-MAX(o.start_ms,p.start_ms))<6*(p.end_ms-p.start_ms)
          FROM guide_airings o WHERE o.guide_id=a.guide_id AND o.current=1 AND o.start_ms<p.end_ms AND o.end_ms>p.start_ms),1)
        """;

    // The guide entry a booking was made from, as long as the booking still stands.
    internal string? CurrentAiring(string programmeId,string channelId) => Db.Scalar<string>("""
        SELECT a.id FROM programmes p JOIN guide_airings a ON a.id=p.airing_id
        WHERE p.id=? AND p.channel_id=? AND (p.projection_state='current' AND a.current=1
          AND a.start_ms=p.start_ms AND a.end_ms=p.end_ms OR
        """ + " " + DroppedFromGuide + ")", programmeId,channelId);

    internal async Task<(string ChannelId, string StreamUrl)?> SnapshotAlternateStreamAsync(
        string programmeId, string primaryChannelId, IReadOnlyList<BackupFeed> plan,
        IReadOnlySet<string> attemptedChannels, IReadOnlySet<Uri> attemptedFeedUrls, CancellationToken ct)
    {
        if (plan.Count==0) return null;
        var sourceId = Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?", primaryChannelId);
        if (sourceId is null) return null;
        using (await LockStreamsAsync(sourceId, ct))
        {
            ct.ThrowIfCancellationRequested();
            var airing = CurrentAiring(programmeId,primaryChannelId);
            if (airing is null) return null;
            var eligible = FeedCaptureHistory.Candidates(this,airing,primaryChannelId,booked:true).Select(feed=>feed.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var feed in plan)
            {
                if (attemptedChannels.Contains(feed.Id) || !eligible.Contains(feed.Id)) continue;
                var reference = Db.Scalar<string>("SELECT stream_ref FROM guide_eligible_channels WHERE id=? AND source_id=?",feed.Id,sourceId);
                if (reference is null) continue;
                var streamUrl = Secrets.Get(reference);
                if (Uri.TryCreate(streamUrl, UriKind.Absolute, out var uri) && !attemptedFeedUrls.Contains(uri))
                    return (feed.Id,streamUrl);
            }
        }
        // A recording that started on a backup copy hasn't tried its own feed yet. It comes last.
        if (attemptedChannels.Contains(primaryChannelId)) return null;
        try
        {
            var streamUrl = await SnapshotChannelStreamAsync(primaryChannelId, ct, programmeId);
            return Uri.TryCreate(streamUrl, UriKind.Absolute, out var uri) && !attemptedFeedUrls.Contains(uri) ? (primaryChannelId,streamUrl) : null;
        }
        catch (InvalidOperationException) { return null; } // the booked feed is no longer usable
    }

    internal static bool SameFallbackChannel(string original, string alternate)
    {
        static string StationName(string name) => FeedPresentationSuffix.Replace(
            string.Join(' ', name.Replace(".", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), "");
        var station = StationName(original);
        return station.Length > 0 && string.Equals(station, StationName(alternate), StringComparison.OrdinalIgnoreCase);
    }

    public void DeleteSecretIfUnreferenced(string reference)
    {
        if (reference == SecretStore.CatalogIdentityReference) return;
        var used = Db.Scalar<long>("SELECT (SELECT COUNT(*) FROM sources WHERE playlist_ref=? OR epg_ref=?)+(SELECT COUNT(*) FROM channels WHERE stream_ref=?)+(SELECT COUNT(*) FROM backup_guides WHERE url_ref=?)", reference, reference, reference, reference);
        if (used == 0) Secrets.Delete(reference);
    }

    public void DeleteSecretsIfUnreferenced(IEnumerable<string> references)
    {
        var distinct = references.Distinct(StringComparer.Ordinal).ToArray();
        // Batch database cleanup with FULL durability; legacy file cleanup follows commit.
        Db.Transaction(() =>
        {
            foreach (var reference in distinct)
                if (reference.StartsWith("db:", StringComparison.Ordinal)) DeleteSecretIfUnreferenced(reference);
        });
        foreach (var reference in distinct)
            if (!reference.StartsWith("db:", StringComparison.Ordinal)) DeleteSecretIfUnreferenced(reference);
    }

    public bool SetupRequired => Db.Scalar<long>("SELECT complete FROM setup_state WHERE id=1") == 0;
    public void Dispose()
    {
        Db.Dispose();
        if (ownsInstanceSemaphore) { instanceSemaphore!.Release(); ownsInstanceSemaphore = false; }
        instanceSemaphore?.Dispose();
        stateLock.Dispose();
    }

    private sealed class GateLease(SemaphoreSlim gate) : IDisposable { public void Dispose() => gate.Release(); }
    private sealed class BothLeases(IDisposable first, IDisposable second) : IDisposable { public void Dispose() { first.Dispose(); second.Dispose(); } }
}
