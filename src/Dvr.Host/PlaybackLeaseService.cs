namespace Dvr.Host;

internal sealed record MachinePlaybackReceipt(string Id, string RecordingId, string OwnerId,
    string ActorUserId, long ActorAuthVersion, string State, DateTimeOffset ExpiresAtUtc,
    int LeaseSeconds, int RenewAfterSeconds);

internal sealed class PlaybackLeaseService
{
    private readonly DvrStore store;
    internal int LeaseSeconds { get; }
    internal int RenewAfterSeconds { get; }

    public PlaybackLeaseService(DvrStore store, IConfiguration configuration)
        : this(store, configuration.GetValue("Dvr:PlaybackLeaseSeconds", 90),
            configuration.GetValue("Dvr:PlaybackRenewSeconds", 20)) { }

    internal PlaybackLeaseService(DvrStore store, int leaseSeconds, int renewSeconds)
    {
        this.store = store;
        LeaseSeconds = Math.Clamp(leaseSeconds, 5, 3600);
        RenewAfterSeconds = Math.Clamp(renewSeconds, 2, Math.Max(2, LeaseSeconds / 2));
    }

    // These predicates deliberately do not join users, sessions or recordings.
    // Revoked actors and orphaned leases still protect retention and consume capacity.
    internal const string ActivePredicate = "ended_ms IS NULL AND expires_ms>?";
    internal static long BrowserCount(DvrStore store, long now) =>
        store.Db.Scalar<long>("SELECT COUNT(*) FROM playback_leases WHERE " + ActivePredicate, now);
    internal static long MachineCount(DvrStore store, long now) =>
        store.Db.Scalar<long>("SELECT COUNT(*) FROM machine_playback_leases WHERE " + ActivePredicate, now);

    // Only trusted SQL expressions supplied by retention may be interpolated here.
    internal static string RetentionGuard(string recordingExpression) =>
        "NOT EXISTS(SELECT 1 FROM (SELECT recording_id,ended_ms,expires_ms FROM playback_leases " +
        "UNION ALL SELECT recording_id,ended_ms,expires_ms FROM machine_playback_leases) p " +
        "WHERE p.recording_id=" + recordingExpression + " AND p." + ActivePredicate + ")";

    private void RequirePlayable(string recordingId)
    {
        if (store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings WHERE id=? COLLATE BINARY AND deletion_state='none'", recordingId) != 1)
            throw new LibraryCommandRefusal(409, "recording-not-playable");
    }

    private T Atomic<T>(Func<T> command, bool write)
    {
        try { return store.Db.Transaction(command); }
        catch (LibraryCommandRefusal) { throw; }
        catch (Exception)
        {
            if (write) throw new LibraryCommandOutcomeUnknown();
            throw new LibraryCommandRefusal(409, "machine-control-read-unavailable");
        }
    }

    internal MachinePlaybackReceipt Create(MachineControlActor actor, string expectedActor, string owner, string recordingId) => Atomic(() =>
    {
        RequireActor(actor, expectedActor);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        RequirePlayable(recordingId);
        if (MachineCount(store, now) >= 128)
            throw new LibraryCommandRefusal(409, "playback-capacity-exceeded");
        var id = Guid.NewGuid().ToString("N");
        var expires = now + LeaseSeconds * 1000L;
        store.Db.Execute("INSERT INTO machine_playback_leases(id,recording_id,owner_id,actor_user_id,actor_auth_version,expires_ms,ended_ms) VALUES(?,?,?,?,?,?,NULL)",
            id, recordingId, owner, actor.UserId, actor.AuthVersion, expires);
        return new MachinePlaybackReceipt(id, recordingId, owner, actor.UserId, actor.AuthVersion,
            "active", DateTimeOffset.FromUnixTimeMilliseconds(expires), LeaseSeconds, RenewAfterSeconds);
    }, true);

    internal MachinePlaybackReceipt Read(MachineControlActor actor, string expectedActor, string owner, string id) => Atomic(() =>
    {
        RequireActor(actor, expectedActor);
        var row = Owned(actor, owner, id, false);
        return Receipt(row, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }, false);

    internal MachinePlaybackReceipt Renew(MachineControlActor actor, string expectedActor, string owner, string id) => Atomic(() =>
    {
        RequireActor(actor, expectedActor);
        var row = Owned(actor, owner, id, true);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (row["ended_ms"] is not null || (long)row["expires_ms"]! <= now)
            throw new LibraryCommandRefusal(410, "playback-lease-expired");
        RequirePlayable((string)row["recording_id"]!);
        var expires = now + LeaseSeconds * 1000L;
        if (store.Db.Execute("UPDATE machine_playback_leases SET expires_ms=? WHERE id=? COLLATE BINARY AND owner_id=? COLLATE BINARY AND actor_user_id=? COLLATE BINARY AND actor_auth_version=? AND ended_ms IS NULL AND expires_ms>?",
            expires, id, owner, actor.UserId, actor.AuthVersion, now) != 1)
            throw new InvalidOperationException();
        return new MachinePlaybackReceipt(id, (string)row["recording_id"]!, owner, actor.UserId,
            actor.AuthVersion, "active", DateTimeOffset.FromUnixTimeMilliseconds(expires), LeaseSeconds, RenewAfterSeconds);
    }, true);

    internal MachinePlaybackReceipt Release(MachineControlActor actor, string expectedActor, string owner, string id) => Atomic(() =>
    {
        RequireActor(actor, expectedActor);
        var row = Owned(actor, owner, id, false);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (row["ended_ms"] is null && store.Db.Execute("UPDATE machine_playback_leases SET ended_ms=? WHERE id=? COLLATE BINARY AND owner_id=? COLLATE BINARY AND actor_user_id=? COLLATE BINARY AND actor_auth_version=? AND ended_ms IS NULL",
            now, id, owner, actor.UserId, actor.AuthVersion) != 1)
            throw new InvalidOperationException();
        return new MachinePlaybackReceipt(id, (string)row["recording_id"]!, owner, actor.UserId,
            actor.AuthVersion, "released", DateTimeOffset.FromUnixTimeMilliseconds((long)row["expires_ms"]!), LeaseSeconds, RenewAfterSeconds);
    }, true);

    private void RequireActor(MachineControlActor actor, string expectedActor)
    {
        actor.RequireCurrent(store);
        if (!string.Equals(expectedActor, actor.UserId, StringComparison.Ordinal))
            throw new LibraryCommandRefusal(409, "machine-actor-changed");
    }

    private IReadOnlyDictionary<string, object?> Owned(MachineControlActor actor, string owner, string id, bool renewal)
    {
        var row = store.Db.Query("SELECT * FROM machine_playback_leases WHERE id=? COLLATE BINARY", id).SingleOrDefault();
        if (row is null)
            throw new LibraryCommandRefusal(renewal ? 410 : 404, renewal ? "playback-lease-expired" : "playback-lease-not-found");
        if (!string.Equals(row["id"] as string, id, StringComparison.Ordinal)
            || !string.Equals(row["owner_id"] as string, owner, StringComparison.Ordinal)
            || !string.Equals(row["actor_user_id"] as string, actor.UserId, StringComparison.Ordinal)
            || row["actor_auth_version"] is not long version || version != actor.AuthVersion)
            throw new LibraryCommandRefusal(404, "playback-lease-not-found");
        return row;
    }

    private MachinePlaybackReceipt Receipt(IReadOnlyDictionary<string, object?> row, long now) => new(
        (string)row["id"]!, (string)row["recording_id"]!, (string)row["owner_id"]!,
        (string)row["actor_user_id"]!, (long)row["actor_auth_version"]!,
        row["ended_ms"] is not null ? "released" : (long)row["expires_ms"]! > now ? "active" : "expired",
        DateTimeOffset.FromUnixTimeMilliseconds((long)row["expires_ms"]!), LeaseSeconds, RenewAfterSeconds);
}
