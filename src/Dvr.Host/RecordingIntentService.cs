using System.Security.Cryptography;
using System.Text.Json;
using Dvr.Core;

namespace Dvr.Host;

internal sealed class RecordingIntentService(
    DvrStore store, RecordingReadinessService readiness,
    ReadOnlyStorageObservation storage, SchedulingService scheduler, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal RecordingIntentReply Read(string userId, string key) => ReadCore(userId, key, null);

    internal RecordingIntentReply Read(MachineControlActor actor, string key) => ReadCore(actor.UserId, key, actor);

    private RecordingIntentReply ReadCore(string userId, string key, MachineControlActor? actor)
    {
        if (!ValidKey(key)) return Problem(422, "recording-intent-invalid");
        return store.Db.Read(() =>
        {
            var row = Receipt(userId, key, actor);
            return row is null ? Problem(404, "recording-intent-not-found")
                : new RecordingIntentReply(200, (string)row["saved_payload"]!);
        });
    }

    internal Task<RecordingIntentReply> CommitAsync(string userId, RecordingIntentRequest request, CancellationToken ct) =>
        CommitCoreAsync(userId, request, ct, null);

    internal Task<RecordingIntentReply> CommitAsync(MachineControlActor actor, RecordingIntentRequest request, CancellationToken ct) =>
        CommitCoreAsync(actor.UserId, request, ct, actor);

    internal Task<RecordingIntentReply> CommitSubscriptionAsync(string userId, RecordingIntentRequest request, Func<bool> stillConsented, CancellationToken ct) =>
        CommitCoreAsync(userId, request, ct, null, stillConsented);

    private async Task<RecordingIntentReply> CommitCoreAsync(string userId, RecordingIntentRequest request, CancellationToken ct, MachineControlActor? actor, Func<bool>? stillConsented = null)
    {
        try
        {
            // Structural HTTP parsing precedes this method. Bind a valid literal
            // actor/key before semantic validation of a potentially changed body.
            if (!ValidKey(request.ClientIntentKey))
                return Problem(422, "recording-intent-invalid");
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Json)));
            var replay = store.Db.Read(() => Replay(userId, request, digest, actor));
            if (replay is not null) return replay;
            Validate(request);

            // Resolve only public metadata. No source secret or filesystem access.
            var sourceId = store.Db.Read(() =>
            {
                actor?.RequireCurrent(store);
                return store.Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?", request.FeedId);
            });
            if (sourceId is null)
                return Refuse(userId, request, digest, 404, "recording-selection-not-found", ct, actor);

            // Someone pressing Record shouldn't have to wait for a guide that takes minutes to come in; the booking follows
            // the new guide like any other.
            using var sourceLock = await store.LockStreamsAsync(sourceId, ct);
            replay = store.Db.Read(() => Replay(userId, request, digest, actor));
            if (replay is not null) return replay;

            var selection = request.Selection;
            RecordingReadinessService.SnapshotState initial;
            try
            {
                initial = store.Db.Read(() =>
                {
                    actor?.RequireCurrent(store);
                    return readiness.Snapshot(selection, ct);
                });
            }
            catch (RecordingReadinessException exception)
            {
                return Refuse(userId, request, digest, exception.Status, exception.Code, ct, actor);
            }
            if (initial.Selection.SourceId != sourceId)
                return Refuse(userId, request, digest, 409, "recording-review-stale", ct, actor);

            // The source gate remains held; the SQLite gate is free during observation.
            actor?.RequireCurrent(store);
            var observation = storage.Observe(initial.Policy, ct);
            var ownership = readiness.ObserveOwnership();
            try
            {
                return store.Db.Transaction(() =>
                {
                    var winner = Replay(userId, request, digest, actor);
                    if (winner is not null) return winner;
                    ct.ThrowIfCancellationRequested();
                    RecordingReadinessService.SnapshotState current;
                    try { current = readiness.Snapshot(selection, ct); }
                    catch (RecordingReadinessException)
                    { throw new IntentRefusal(409, "recording-review-stale"); }
                    if (current != initial || current.CatalogueVersion != request.ExpectedCatalogueVersion
                        || current.Policy.Version != request.ExpectedSettingsVersion || observation.Expired)
                        throw new IntentRefusal(409, "recording-review-stale");

                    var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
                    if (stillConsented is not null && !stillConsented()) throw new IntentRefusal(409,"series-subscription-changed");
                    var blockers = readiness.AdmissionInTransaction(selection, current, observation, now, ownership);
                    if (blockers.Count != 0) throw new IntentRefusal(409, blockers[0]);

                    // New keys never adopt an existing job, except one that was cancelled before it recorded anything.
                    if (store.Db.Scalar<string>("""
                        SELECT j.id FROM jobs j JOIN programmes p ON p.id=j.programme_id WHERE p.airing_id=? AND p.channel_id=? LIMIT 1
                        """, request.AiringId, request.FeedId) is { } before && !scheduler.CanBookAgain(before))
                        throw new IntentRefusal(409, BookingLimits.AlreadyBooked);
                    if (observation.Expired) throw new IntentRefusal(409, "recording-review-stale");
                    ct.ThrowIfCancellationRequested();
                    if (!current.Selection.Enabled)
                    {
                        var changed = store.Db.Execute("""
                            UPDATE channels SET enabled=1,version=version+1
                            WHERE id=? AND source_id=? AND enabled=0 AND version=?
                            """, request.FeedId, sourceId, current.Selection.FeedVersion);
                        if (changed != 1) throw new IntentRefusal(409, "recording-review-stale");
                    }
                    var programmeId = GuideCatalog.Materialize(store.Db, request.FeedId, request.AiringId);
                    if (store.Db.Scalar<long>("""
                        SELECT COUNT(*) FROM programmes WHERE id=? AND channel_id=? AND airing_id=?
                          AND start_ms=? AND end_ms=? AND projection_state='current'
                        """, programmeId, request.FeedId, request.AiringId,
                        current.Selection.StartMs, current.Selection.EndMs) != 1)
                        throw new IntentRefusal(409, "recording-selection-not-found");
                    var job = scheduler.ScheduleOnceInTransaction(programmeId,
                        request.PrePaddingSeconds, request.PostPaddingSeconds, now);
                    if (!job.Created || job.State != "scheduled" || store.Db.Scalar<long>("""
                        SELECT COUNT(*) FROM jobs WHERE id=? AND recording_id=? AND channel_id=?
                          AND programme_id=? AND start_ms BETWEEN ? AND ? AND end_ms BETWEEN ? AND ? AND state='scheduled'
                        """, job.JobId, job.RecordingId, request.FeedId, programmeId,
                        current.PaddedStart, current.Selection.StartMs, current.Selection.EndMs, current.PaddedEnd) != 1)
                        throw new IntentRefusal(409, "one-ingest-conflict");
                    var payload = JsonSerializer.Serialize(new RecordingIntentCommitted(
                        request.ClientIntentKey, "committed", job.JobId, job.RecordingId,
                        programmeId, request.FeedId, "scheduled-with-unverified-compatibility"), Json);
                    Save(userId, request, digest, "committed", 201, payload,
                        "scheduled-with-unverified-compatibility", now, job.JobId, programmeId, actor);
                    // Read UTC again after all publication inserts, including the
                    // receipt. A time blocker must roll back the entire publication.
                    var finalNow = clock.GetUtcNow().ToUnixTimeMilliseconds();
                    var finalBlockers = RecordingReadinessService.TimeBlockers(selection, current, finalNow);
                    if (finalBlockers.Count != 0) throw new IntentRefusal(409, finalBlockers[0]);
                    if (finalNow > current.Selection.StartMs)
                    {
                        store.Db.Execute("UPDATE jobs SET reason='late-start' WHERE id=?", job.JobId);
                        store.Db.Execute("UPDATE recordings SET coverage_uncertain=1 WHERE id=?", job.RecordingId);
                    }
                    if (observation.Expired) throw new IntentRefusal(409, "recording-review-stale");
                    if (!readiness.OwnershipAllowsInTransaction(current, ownership, finalNow))
                        throw new IntentRefusal(409, "ingest-ownership-unverified");
                    ct.ThrowIfCancellationRequested();
                    return new RecordingIntentReply(201, payload);
                });
            }
            catch (IntentRefusal refusal)
            { return Refuse(userId, request, digest, refusal.Status, refusal.Code, ct, actor); }
            catch (ScheduleException exception)
            { return Refuse(userId, request, digest, 409, exception.Message == BookingLimits.TooManyCourt ? BookingLimits.TooManyCourt : BookingLimits.TooMany, ct, actor); }
        }
        catch (LibraryCommandRefusal) { throw; }
        catch (RecordingReadinessException exception) { return Problem(exception.Status, exception.Code); }
        catch (OperationCanceledException) { return Problem(409, "recording-intent-cancelled"); }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or OverflowException)
        {
            // SQLite may have failed during commit or rollback. Do not persist a
            // refusal or claim rollback; the frozen actor/key needs GET readback.
            return new RecordingIntentReply(409, JsonSerializer.Serialize(new
            {
                type = "about:blank", code = "recording-intent-unavailable",
                title = "recording-intent-unavailable", status = 409,
                clientIntentKey = request.ClientIntentKey,
                state = "unknown", reconciliationRequired = true
            }, Json));
        }
    }

    private RecordingIntentReply Refuse(string userId, RecordingIntentRequest request,
        string digest, int status, string code, CancellationToken ct, MachineControlActor? actor) => store.Db.Transaction(() =>
    {
        var winner = Replay(userId, request, digest, actor);
        if (winner is not null) return winner;
        ct.ThrowIfCancellationRequested();
        var payload = JsonSerializer.Serialize(new RecordingIntentRefused(
            "about:blank", code, code, status, request.ClientIntentKey, "refused"), Json);
        Save(userId, request, digest, "refused", status, payload, code,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, null, actor);
        ct.ThrowIfCancellationRequested();
        return new RecordingIntentReply(status, payload);
    });

    private IReadOnlyDictionary<string, object?>? Receipt(string userId, string key, MachineControlActor? actor)
    {
        RequireTransaction();
        RequireActor(userId, actor);
        return store.Db.Query("SELECT body_digest,state,saved_status,saved_payload FROM recording_intents WHERE user_id=? AND client_key=?", userId, key).SingleOrDefault();
    }

    private RecordingIntentReply? Replay(string userId, RecordingIntentRequest request, string digest, MachineControlActor? actor)
    {
        var row = Receipt(userId, request.ClientIntentKey, actor);
        if (row is null) return null;
        if ((string)row["body_digest"]! != digest) return Problem(409, "recording-intent-body-conflict");
        return new RecordingIntentReply((string)row["state"]! == "committed" ? 200 : checked((int)(long)row["saved_status"]!), (string)row["saved_payload"]!);
    }

    private void Save(string userId, RecordingIntentRequest request, string digest, string state,
        int status, string payload, string code, long now, string? jobId, string? programmeId, MachineControlActor? actor)
    {
        RequireTransaction();
        RequireActor(userId, actor);
        store.Db.Execute("""
            INSERT INTO recording_intents(user_id,client_key,body_digest,state,job_id,programme_id,
              channel_id,result_code,created_ms,saved_status,saved_payload)
            VALUES(?,?,?,?,?,?,?,?,?,?,?)
            """, userId, request.ClientIntentKey, digest, state, jobId, programmeId,
            request.FeedId, code, now, status, payload);
    }

    private void RequireActor(string userId, MachineControlActor? actor)
    {
        if (actor is null) return;
        actor.RequireCurrent(store);
        if (!string.Equals(userId, actor.UserId, StringComparison.Ordinal))
            throw new LibraryCommandRefusal(409, "machine-actor-changed");
    }

    private void RequireTransaction()
    {
        if (!store.Db.IsInTransaction) throw new InvalidOperationException("intent-transaction-required");
    }

    internal static bool ValidKey(string? key) => key is { Length: 36 }
        && Guid.TryParseExact(key, "D", out var parsed) && parsed.ToString("D") == key;

    private static void Validate(RecordingIntentRequest request)
    {
        if (!ValidKey(request.ClientIntentKey)
            || request.ExpectedCatalogueVersion is not { Length: 64 }
            || request.ExpectedCatalogueVersion.Any(c => !char.IsAsciiHexDigit(c))
            || request.ExpectedSettingsVersion < 1)
            throw new RecordingReadinessException(RecordingReadinessError.QueryInvalid);
        RecordingReadinessService.Validate(request.Selection);
    }

    internal static RecordingIntentReply Problem(int status, string code) => new(status,
        JsonSerializer.Serialize(new RecordingReadinessProblem("about:blank", code, code, status), Json));

    private sealed class IntentRefusal(int status, string code) : Exception
    {
        internal int Status { get; } = status;
        internal string Code { get; } = code;
    }
}
