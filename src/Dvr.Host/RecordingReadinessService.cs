using Dvr.Core;

namespace Dvr.Host;

internal sealed class RecordingReadinessService(
    DvrStore store, FindService find, ReadOnlyStorageObservation storage, ProcessSupervisor? supervisor = null)
{
    private const long MaximumTime = 253402300799999;
    private const long MinimumTime = -62135596800000;
    // A listing from a few days ago is far better than no recording. Bookings follow when the next guide moves a show,
    // and an old guide is warned about elsewhere.
    internal const long MaximumGuideAge = 7L * 86_400_000;

    internal RecordingReadinessDto Review(RecordingReadinessRequest request, CancellationToken ct) =>
        ReviewCore(request, ct, null);

    internal RecordingReadinessDto Review(MachineControlActor actor, RecordingReadinessRequest request, CancellationToken ct) =>
        ReviewCore(request, ct, actor);

    private RecordingReadinessDto ReviewCore(RecordingReadinessRequest request, CancellationToken ct, MachineControlActor? actor)
    {
        Validate(request);
        // Keep filesystem and supervisor observation outside the SQLite gate.
        var initial = store.Db.Read(() =>
        {
            actor?.RequireCurrent(store);
            return Snapshot(request, ct);
        });
        actor?.RequireCurrent(store);
        var observation = storage.Observe(initial.Policy, ct);
        var ownership = ObserveOwnership();
        return store.Db.Read(() =>
        {
            actor?.RequireCurrent(store);
            ct.ThrowIfCancellationRequested();
            SnapshotState current;
            try { current = Snapshot(request, ct); }
            catch (RecordingReadinessException exception) when (exception.Status == 404)
            {
                throw new RecordingReadinessException(RecordingReadinessError.ReviewStale);
            }
            if (current != initial || observation.Expired)
                throw new RecordingReadinessException(RecordingReadinessError.ReviewStale);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var selection = current.Selection;
            var blockers = AdmissionInTransaction(request, current, observation, now, ownership);
            var activationRequired = !selection.Enabled;
            var late = now > selection.StartMs;
            ct.ThrowIfCancellationRequested();
            return new RecordingReadinessDto(request.AiringId, request.FeedId,
                blockers.Count == 0, blockers.ToArray(), activationRequired,
                "unverified", late, current.CatalogueVersion, current.Policy.Version);
        });
    }

    internal List<string> AdmissionInTransaction(RecordingReadinessRequest request,
        SnapshotState current, RecordingStorageObservation observation, long now,
        CaptureOwnershipObservation? ownership = null)
    {
        if (!store.Db.IsInTransaction) throw new InvalidOperationException("recording-transaction-required");
        var selection = current.Selection;
        var blockers = new List<string>();
        if (observation.Blocker is not null) blockers.Add(observation.Blocker);
        if (!selection.Enabled && !request.ActivateFeed) blockers.Add("recording-activation-required");
        if (!request.AcknowledgeUnverifiedCompatibility) blockers.Add("recording-compatibility-ack-required");
        blockers.AddRange(TimeBlockers(request, current, now));
        var title = store.Db.Scalar<string>("SELECT title FROM guide_airings WHERE id=?", request.AiringId) ?? "";
        if (BookingLimits.Booked(store.Db, request.AiringId)) blockers.Add(BookingLimits.AlreadyBooked);
        if (ExtraTime.Fit(store.Db, title, current.PaddedStart, current.PaddedEnd, selection.StartMs, selection.EndMs).Refused is { } conflict) blockers.Add(conflict);
        if (!OwnershipAllowsInTransaction(current, ownership, now))
            blockers.Add("ingest-ownership-unverified");
        return blockers;
    }

    internal CaptureOwnershipObservation? ObserveOwnership() => supervisor?.ObserveCapture();

    internal bool OwnershipAllowsInTransaction(SnapshotState current,
        CaptureOwnershipObservation? observation, long now)
    {
        if (!store.Db.IsInTransaction) throw new InvalidOperationException("recording-transaction-required");
        if (IngestPolicy.Max > 1) return MultiIngestOwnershipAllows(current, now);
        // Bound the result even for corrupt or legacy databases. More than one
        // unresolved lease always refuses; never filter unknown entries away.
        var leases = store.Db.Query("SELECT * FROM ingest_leases WHERE released_ms IS NULL OR state IN ('active','draining','quarantine','lost') LIMIT 2");
        if (leases.Count == 0) return observation is null;
        if (leases.Count != 1 || observation is null || current.PaddedStart <= now) return false;
        var lease = leases[0];
        if (lease["state"] as string != "active" || lease["worker_state"] as string != "running"
            || lease["released_ms"] is not null || lease["local_closed_ms"] is not null
            || CaptureWorkerIdentity.Read(lease) != observation.Identity) return false;
        var worker = observation.Identity;
        var jobs = store.Db.Query("""
            SELECT j.start_ms,j.end_ms,MIN(j.end_ms,COALESCE(p.end_ms,j.end_ms)) AS show_end FROM jobs j JOIN recordings r ON r.id=j.recording_id
            LEFT JOIN programmes p ON p.id=j.programme_id
            WHERE j.id=? AND j.state='recording' AND r.job_id=j.id
              AND r.status='growing' AND r.deletion_state='none'
              AND NOT EXISTS(SELECT 1 FROM finalization_outputs f WHERE f.recording_id=r.id)
            LIMIT 2
            """, worker.JobId);
        if (jobs.Count != 1 || (long)jobs[0]["start_ms"]! > now
            || (long)jobs[0]["end_ms"]! <= now
            || (long)jobs[0]["show_end"]! > current.Selection.StartMs) return false;
        // Only zero-time native handle/job queries occur here. The supervisor
        // never invokes a database callback while holding its registry lock.
        return supervisor?.ValidateCapture(observation) == true;
    }

    // With several ingest slots every unresolved lease must be a healthy local capture.
    // Lost, quarantined or draining ownership still refuses. A free slot admits any
    // window; when every slot is busy one of them must finish before the booking starts.
    private bool MultiIngestOwnershipAllows(SnapshotState current, long now)
    {
        var leases = store.Db.Query("SELECT * FROM ingest_leases WHERE released_ms IS NULL OR state IN ('active','draining','quarantine','lost') LIMIT 9");
        if (leases.Count == 0) return true;
        if (leases.Count > IngestPolicy.Max) return false;
        foreach (var lease in leases)
            if (lease["state"] as string != "active" || lease["released_ms"] is not null || lease["local_closed_ms"] is not null
                || lease["worker_phase"] as string == "finalizing" && leases.Count >= IngestPolicy.Max)
                return false;
        if (leases.Count < IngestPolicy.Max) return true;
        if (current.PaddedStart <= now) return false;
        var stillRunning = 0;
        foreach (var lease in leases)
        {
            var end = store.Db.Scalar<long?>("SELECT MIN(j.end_ms,COALESCE(p.end_ms,j.end_ms)) FROM jobs j LEFT JOIN programmes p ON p.id=j.programme_id WHERE j.id=? AND j.state='recording'", (string)lease["job_id"]!);
            if (end is null) return false;
            if (end > current.Selection.StartMs) stillRunning++;
        }
        return stillRunning < IngestPolicy.Max;
    }

    internal SnapshotState Snapshot(RecordingReadinessRequest request, CancellationToken ct)
    {
        if (!store.Db.IsInTransaction) throw new InvalidOperationException("recording-transaction-required");
        ct.ThrowIfCancellationRequested();
        var row = store.Db.Query("""
            SELECT a.guide_id,a.start_ms,a.end_ms,a.generation AS airing_generation,
                   a.current AS airing_current,g.source_id,g.guide_key,
                   g.generation AS guide_generation,g.last_success_ms,
                   s.enabled AS source_enabled,s.version AS source_version,
                   s.catalog_generation,s.last_import_ms,
                   c.source_id AS feed_source_id,c.guide_key AS feed_guide_key,c.suggested_guide_key,
                   c.enabled AS feed_enabled,c.version AS feed_version,
                   c.catalog_state,c.guide_override_state,c.last_seen_generation
            FROM guide_airings a
            JOIN source_guides g ON g.id=a.guide_id
            JOIN sources s ON s.id=g.source_id
            CROSS JOIN guide_eligible_channels c
            WHERE a.id=? AND c.id=?
            LIMIT 1
            """, request.AiringId, request.FeedId).SingleOrDefault();
        if (row is null && store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM guide_mapping_conflicts WHERE channel_id=?)",request.FeedId)==1)
            throw new RecordingReadinessException(RecordingReadinessError.StationMismatch);
        if (row is null || Number(row, "airing_current") != 1 || Number(row, "source_enabled") != 1
            || Text(row, "catalog_state") != "active" || Text(row, "guide_override_state") == "cleared"
            || row["feed_guide_key"] is not string feedGuide || feedGuide.Length == 0
            || Text(row, "guide_override_state") == "manual" && row["suggested_guide_key"] as string != feedGuide
            || Text(row, "source_id") != Text(row, "feed_source_id") || Text(row, "guide_key") != feedGuide
            || Number(row, "airing_generation") != Number(row, "catalog_generation")
            || Number(row, "guide_generation") != Number(row, "catalog_generation")
            || Number(row, "last_seen_generation") != Number(row, "catalog_generation"))
            throw new RecordingReadinessException(RecordingReadinessError.SelectionNotFound);

        var selection = new SelectionState(Text(row, "guide_id"), Text(row, "source_id"),
            Text(row, "guide_key"), Number(row, "start_ms"), Number(row, "end_ms"),
            Number(row, "catalog_generation"), Number(row, "source_version"), Number(row, "feed_version"),
            Number(row, "feed_enabled") == 1, row["last_import_ms"] as long?,
            Number(row, "last_success_ms"), Text(row, "guide_override_state"));
        var (start, end) = Window(selection.StartMs, selection.EndMs, request);
        var settings = store.Db.Query("SELECT version,storage_approved,reserve_bytes,quota_bytes,root_volume,root_file_id FROM settings WHERE id=1").Single();
        var policy = new RecordingStoragePolicy(Number(settings, "version"), Number(settings, "storage_approved") == 1,
            settings["reserve_bytes"] as long?, settings["quota_bytes"] as long?,
            settings["root_volume"] as string, settings["root_file_id"] as string);
        var version = find.CatalogueVersion();
        ct.ThrowIfCancellationRequested();
        return new(selection, policy, version, start, end);
    }

    // Shared by initial admission and the final publication check. No overlap
    // query here: final publication already contains this intent's own job.
    internal static List<string> TimeBlockers(RecordingReadinessRequest request,
        SnapshotState current, long now)
    {
        var blockers = new List<string>();
        var selection = current.Selection;
        // Padding never extends the actual airing's eligibility.
        if (selection.EndMs <= now) blockers.Add("recording-airing-ended");
        if (!Fresh(selection.SourceLastImportMs, now) || !Fresh(selection.GuideLastSuccessMs, now))
            blockers.Add("guide-stale-or-not-imported");
        if (now > selection.StartMs && !request.AcknowledgeLateStart)
            blockers.Add("recording-late-start-ack-required");
        return blockers;
    }

    private static bool Fresh(long? timestamp, long now) =>
        timestamp is long value && value > 0 && value <= now && now - value <= MaximumGuideAge;

    private static (long Start, long End) Window(long start, long end, RecordingReadinessRequest request)
    {
        if (start < MinimumTime || end > MaximumTime)
            throw new RecordingReadinessException(RecordingReadinessError.WindowInvalid);
        try
        {
            var padded = SchedulePlanner.PaddedWindow(start, end, request.PrePaddingSeconds, request.PostPaddingSeconds);
            if (padded.StartMs < MinimumTime || padded.EndMs > MaximumTime)
                throw new RecordingReadinessException(RecordingReadinessError.WindowInvalid);
            return padded;
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException)
        {
            throw new RecordingReadinessException(RecordingReadinessError.WindowInvalid);
        }
    }

    internal static void Validate(RecordingReadinessRequest request)
    {
        foreach (var id in new[] { request.AiringId, request.FeedId })
            if (id is not { Length: > 0 and <= 128 } || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                throw new RecordingReadinessException(RecordingReadinessError.QueryInvalid);
        try { SchedulePlanner.ValidatePadding(request.PrePaddingSeconds, request.PostPaddingSeconds); }
        catch (ArgumentException) { throw new RecordingReadinessException(RecordingReadinessError.PaddingInvalid); }
    }

    private static long Number(IReadOnlyDictionary<string, object?> row, string key) => (long)row[key]!;
    private static string Text(IReadOnlyDictionary<string, object?> row, string key) => (string)row[key]!;

    internal sealed record SelectionState(string GuideId, string SourceId, string GuideKey,
        long StartMs, long EndMs, long Generation, long SourceVersion, long FeedVersion,
        bool Enabled, long? SourceLastImportMs, long GuideLastSuccessMs, string MappingState);
    internal sealed record SnapshotState(SelectionState Selection, RecordingStoragePolicy Policy,
        string CatalogueVersion, long PaddedStart, long PaddedEnd);
}
