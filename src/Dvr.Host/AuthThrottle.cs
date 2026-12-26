namespace Dvr.Host;

internal sealed class AuthThrottle(DvrStore store)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Block = TimeSpan.FromMinutes(5);
    private const int MaximumFailures = 5;

    internal bool IsBlocked(string scope, long nowMs)
    {
        var row = store.Db.Query("SELECT blocked_until_ms FROM auth_attempts WHERE scope=? ORDER BY bucket_ms DESC LIMIT 1", scope).SingleOrDefault();
        return row?["blocked_until_ms"] is long until && until > nowMs;
    }

    // Counts the attempt before it is looked at, because checking a password takes a while: guesses sent at the same moment
    // would all get in before the first one is counted. Success takes it back.
    internal bool Try(string scope, long nowMs) => store.Db.Transaction(() =>
    {
        if (IsBlocked(scope, nowMs)) return false;
        Count(scope, nowMs);
        return true;
    });

    internal void Failure(string scope, long nowMs) => store.Db.Transaction(() => Count(scope, nowMs));

    private void Count(string scope, long nowMs)
    {
        var bucket = nowMs - nowMs % (long)Window.TotalMilliseconds;
        store.Db.Execute("INSERT INTO auth_attempts(scope,bucket_ms,failures) VALUES(?,?,1) ON CONFLICT(scope,bucket_ms) DO UPDATE SET failures=failures+1", scope, bucket);
        var failures = store.Db.Scalar<long>("SELECT failures FROM auth_attempts WHERE scope=? AND bucket_ms=?", scope, bucket);
        if (failures >= MaximumFailures) store.Db.Execute("UPDATE auth_attempts SET blocked_until_ms=? WHERE scope=? AND bucket_ms=?", nowMs + (long)Block.TotalMilliseconds, scope, bucket);
        store.Db.Execute("DELETE FROM auth_attempts WHERE bucket_ms<?", nowMs - (long)TimeSpan.FromDays(1).TotalMilliseconds);
    }

    internal void Success(string scope) => store.Db.Execute("DELETE FROM auth_attempts WHERE scope=?", scope);
}
