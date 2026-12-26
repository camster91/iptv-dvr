namespace Dvr.Host;

internal static class ControlReadModels
{
    internal static object Settings(DvrStore store, StorageGate storage)
    {
        var s = store.Db.Query("SELECT reserve_bytes,quota_bytes,storage_approved,retention_enabled,version,root_volume,root_file_id FROM settings WHERE id=1").Single();
        var approved = storage.ConfigurationIssue(s) is null;
        return new { version = s["version"], displayTimezone = HomeTime.Name, ingestLimit = IngestPolicy.Max, catchupEnabled = false, retentionDays = 60, retentionExecutionEnabled = (long)s["retention_enabled"]! == 1, storageRoot = store.MediaRoot, storageRootApproved = approved, freeSpaceReserveBytes = s["reserve_bytes"], quotaBytes = s["quota_bytes"], usedBytes = (long?)null, availableFreeBytes = storage.AvailableFreeBytes(), storagePolicyApproved = approved, plexEnabled = store.PlexExportConfigured };
    }

    internal sealed record ActivitySnapshot(
        string QuiescenceState, int ActiveOperations, long BrowserPlaybackLeases,
        long MachinePlaybackLeases, string MachinePlaybackState,
        long UnreleasedIngestLeases, long UnresolvedFinalizationOutputs,
        long ActiveJobs, long FutureScheduledJobs, bool CanStop,
        string StopAuthorization, string AdmissionCoverage);

    internal static ActivitySnapshot Activity(DvrStore store)
    {
        var gate = store.Activity.Snapshot();
        return store.Db.Read(() =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var playback = PlaybackLeaseService.BrowserCount(store, now);
            var machinePlayback = PlaybackLeaseService.MachineCount(store, now);
            var ingest = store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IS NULL OR state<>'released'");
            var outputs = store.Db.Scalar<long>("SELECT COUNT(*) FROM finalization_outputs WHERE state IS NULL OR state NOT IN ('published','deleted')");
            var jobs = store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE state IS NULL OR state NOT IN ('scheduled','complete','partial','failed','cancelled','missed')");
            var scheduled = store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE state='scheduled'");
            return new ActivitySnapshot(gate.Phase, gate.ActiveOperations, playback, machinePlayback, "supported",
                ingest, outputs, jobs, scheduled, false, "unavailable", "http-and-hosted-producers");
        });
    }

    internal static object Health(DvrStore store, StorageGate storage, IConfiguration configuration)
    {
        var enabled = configuration.GetValue("Dvr:AutomaticGuideRefreshEnabled", true);
        var intervalHours = AutomaticGuideRefreshPolicy.IntervalHours(configuration.GetValue("Dvr:AutomaticGuideRefreshIntervalHours", 6));
        var actorConfigured = (LocalMcpControlService.ConfiguredActor(configuration) ?? AutomaticGuideRefreshWorker.SoleOwner(store)) is not null;
        var run = store.Db.Query("SELECT source_id FROM automatic_guide_refresh_run WHERE id=1").Single();
        var activeSource = run["source_id"] as string;
        var hasRunMarker = activeSource is not null;
        var refresh = hasRunMarker
            ? store.Db.Query("SELECT source_id,last_success_ms,last_attempt_ms,next_retry_ms,last_code,quarantined FROM automatic_guide_refresh_status WHERE source_id=?", activeSource).SingleOrDefault()
            : store.Db.Query("SELECT source_id,last_success_ms,last_attempt_ms,next_retry_ms,last_code,quarantined FROM automatic_guide_refresh_status ORDER BY last_attempt_ms DESC,rowid DESC LIMIT 1").SingleOrDefault();
        static long? Timestamp(object? value) => value is long timestamp && timestamp >= AutomaticGuideRefreshPolicy.MinimumTimestampMs && timestamp <= AutomaticGuideRefreshPolicy.MaximumTimestampMs ? timestamp : null;
        var sourceId = hasRunMarker ? activeSource : refresh?["source_id"] as string;
        if (sourceId is null || !LocalMcpMetadataService.ValidSourceId(sourceId)) sourceId = null;
        var attempt = Timestamp(refresh?["last_attempt_ms"]);
        var success = Timestamp(refresh?["last_success_ms"]);
        if (success is not null && attempt is not null && success > attempt) success = null;
        var persistedCode = refresh?["last_code"] as string;
        var code = hasRunMarker ? "machine-command-outcome-unknown"
            : !enabled ? "automatic-refresh-disabled"
            : !actorConfigured ? "automatic-refresh-actor-unconfigured"
            : AutomaticGuideRefreshCodes.IsFinite(persistedCode) || persistedCode == "ok" ? persistedCode! : "automatic-refresh-not-due";
        var automaticGuideRefresh = new { enabled, intervalHours, actorConfigured, sourceId, lastSuccessMs = success, lastAttemptMs = attempt, nextRetryMs = Timestamp(refresh?["next_retry_ms"]), code, quarantined = hasRunMarker || (code == "machine-command-outcome-unknown" && refresh is not null && (long)refresh["quarantined"]! == 1) };
        var active = store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IN ('active','draining','quarantine','lost')");
        var policy = store.Db.Query("SELECT reserve_bytes,quota_bytes,storage_approved,root_volume,root_file_id FROM settings WHERE id=1").Single();
        var storageIssue = storage.ConfigurationIssue(policy);
        var configured = storageIssue is null;
        var issues = new List<string>(); if (storageIssue is not null) issues.Add(storageIssue); if (store.SetupRequired) issues.Add("administrator-setup-required");
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM series_rules WHERE enabled=1)") != 0)
            issues.Add("series-automation-paused-needs-review");
        var stale = store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sources WHERE enabled=1 AND (last_import_ms IS NULL OR last_import_ms<?))", DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds()) != 0;
        if (stale) issues.Add("guide-stale-or-not-imported");
        return new { status = issues.Count == 0 ? "ready" : "notReady", utcNow = DateTimeOffset.UtcNow, displayTimezone = HomeTime.Name, ingestLimit = IngestPolicy.Max, activeLocalIngests = Math.Min(IngestPolicy.Max, active), externalSessions = "unknown", activity = Activity(store), staleGuide = stale, automaticGuideRefresh, storagePolicyConfigured = configured, seriesAutomationEnabled = false, seriesAutomationState = "paused-needs-review", legacyRecordingCreationEnabled = false, recordingCreationMode = "one-off-intent", issues, plexEnabled = store.PlexExportConfigured };
    }
}
