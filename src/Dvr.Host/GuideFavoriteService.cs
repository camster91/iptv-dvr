namespace Dvr.Host;

internal sealed record GuideFavorite(string GuideId, bool IsFavorite, long Version, bool Available);

internal sealed class GuideFavoriteService(DvrStore store)
{
    internal GuideFavorite Get(string actor, string guideId, MachineControlActor? machine = null)
    {
        ValidateActor(actor);
        return store.Db.Transaction(() =>
        {
            RequireMachine(actor, machine);
            return Read(actor, guideId);
        });
    }

    internal GuideFavorite Set(string actor, string guideId, bool? isFavorite, long? expectedVersion, MachineControlActor? machine = null)
    {
        ValidateActor(actor);
        if (isFavorite is null) throw new FindException(422, "favorite-value-invalid");
        if (expectedVersion is null or < 0) throw new FindException(422, "favorite-version-invalid");
        return Atomic(() =>
        {
            RequireMachine(actor, machine);
            var current = Read(actor, guideId);
            if (current.Version != expectedVersion.Value) throw new FindException(409, "favorite-version-conflict");
            if (isFavorite.Value && !current.Available) throw new FindException(409, "favorite-guide-unavailable");
            if (current.IsFavorite == isFavorite.Value) return current;
            if (current.Version == long.MaxValue) throw new FindException(409, "favorite-version-conflict");
            var next = current.Version + 1;
            var changed = current.Version == 0
                ? store.Db.Execute("INSERT INTO guide_favorites(user_id,guide_id,is_favorite,version) VALUES(?,?,?,1) ON CONFLICT(user_id,guide_id) DO NOTHING", actor, guideId, isFavorite.Value)
                : store.Db.Execute("UPDATE guide_favorites SET is_favorite=?,version=? WHERE user_id=? AND guide_id=? AND version=?", isFavorite.Value, next, actor, guideId, current.Version);
            if (changed != 1) throw new FindException(409, "favorite-version-conflict");
            return new GuideFavorite(guideId, isFavorite.Value, next, current.Available);
        });
    }

    private T Atomic<T>(Func<T> command)
    {
        try { return store.Db.Transaction(command); }
        catch (FindException) { throw; }
        catch (LibraryCommandRefusal) { throw; }
        // Includes BEGIN, SQL and uncertain COMMIT failures. Never retry or
        // infer the command outcome from a rollback attempt.
        catch (Exception) { throw new LibraryCommandRefusal(503, "machine-command-outcome-unknown"); }
    }

    private GuideFavorite Read(string actor, string guideId)
    {
        var row = store.Db.Query("""
            SELECT g.id,COALESCE(f.is_favorite,0) AS is_favorite,COALESCE(f.version,0) AS version,
              CASE WHEN s.enabled=1 AND g.generation=s.catalog_generation AND EXISTS (
                SELECT 1 FROM guide_eligible_channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
                  AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
                  AND c.last_seen_generation=s.catalog_generation) THEN 1 ELSE 0 END AS available
            FROM source_guides g JOIN sources s ON s.id=g.source_id
            LEFT JOIN guide_favorites f ON f.user_id=? AND f.guide_id=g.id
            WHERE g.id=?
            """, actor, guideId).SingleOrDefault()
            ?? throw new FindException(404, "favorite-guide-not-found");
        return new GuideFavorite((string)row["id"]!, (long)row["is_favorite"]! == 1,
            (long)row["version"]!, (long)row["available"]! == 1);
    }

    private void RequireMachine(string actor, MachineControlActor? machine)
    {
        if (machine is null) return;
        if (!string.Equals(machine.UserId, actor, StringComparison.Ordinal))
            throw new FindException(409, "machine-actor-changed");
        machine.RequireCurrent(store);
    }

    private static void ValidateActor(string actor)
    {
        if (string.IsNullOrWhiteSpace(actor)) throw new FindException(401, "favorite-auth-required");
    }
}
