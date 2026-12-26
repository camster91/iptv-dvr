using System.Security.Cryptography;
using Dvr.Core;

namespace Dvr.Host;

// No cached grants or decrypted keys. A lease belongs to one HTTP request.
internal sealed class ApiCredentialStore(DvrStore store)
{
    internal ApiCredentialLease? Load(string id)
    {
        var row = store.Db.Query("SELECT actor_user_id,actor_auth_version,protected_key FROM api_credentials WHERE id=? COLLATE BINARY", id).SingleOrDefault();
        if (row is null) return null;
        var encrypted = Convert.FromBase64String((string)row["protected_key"]!);
        byte[]? clear = null;
        try
        {
            if (encrypted.Length is < 1 or > 16384) throw new InvalidOperationException();
            using var root = LocalMcpPrivateFiles.OpenDirectory(store.StateRoot);
            clear = SecretStore.UnprotectNativeCurrentUser(store.StateRoot, encrypted);
            if (clear.Length != 32) throw new InvalidOperationException();
            var lease = new ApiCredentialLease(id,
                new MachineControlActor((string)row["actor_user_id"]!, (long)row["actor_auth_version"]!), clear);
            clear = null;
            return lease;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (clear is not null) CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal string? CurrentRefusal(ApiCredentialLease lease)
    {
        var row = store.Db.Query("SELECT actor_user_id,actor_auth_version,revoked_ms FROM api_credentials WHERE id=? COLLATE BINARY", lease.Id).SingleOrDefault();
        if (row is null || row["revoked_ms"] is not null) return "api-credential-revoked";
        if (!string.Equals(row["actor_user_id"] as string, lease.Actor.UserId, StringComparison.Ordinal)
            || row["actor_auth_version"] is not long version || version != lease.Actor.AuthVersion)
            return "api-credential-actor-revoked";
        try { lease.Actor.RequireCurrent(store); }
        catch (LibraryCommandRefusal) { return "api-credential-actor-revoked"; }
        return null;
    }

    internal object Create(HttpContext context, string name)
    {
        var id = Guid.NewGuid().ToString("N");
        var key = RandomNumberGenerator.GetBytes(32);
        byte[]? encrypted = null;
        try
        {
            using var root = LocalMcpPrivateFiles.OpenDirectory(store.StateRoot);
            encrypted = SecretStore.ProtectNativeCurrentUser(store.StateRoot, key);
            if (encrypted.Length is < 1 or > 16384) throw new InvalidOperationException();
            var protectedKey = Convert.ToBase64String(encrypted);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var actor = store.Db.Transaction(() =>
            {
                var current = RequireBrowser(context);
                // Tombstones retain their keys to authenticate signed revocation refusals.
                // The bound includes those tombstones; inventories cannot grow indefinitely.
                if (store.Db.Scalar<long>("SELECT COUNT(*) FROM api_credentials") >= 32)
                    throw new LibraryCommandRefusal(409, "api-credential-limit");
                context.RequestAborted.ThrowIfCancellationRequested();
                store.Db.Execute("INSERT INTO api_credentials(id,name,actor_user_id,actor_auth_version,scope,protected_key,created_ms) VALUES(?,?,?,?,'read',?,?)",
                    id, name, current.UserId, current.AuthVersion, protectedKey, now);
                return current;
            });
            var saved = store.Db.Query("SELECT name,actor_user_id,actor_auth_version,protected_key,revoked_ms FROM api_credentials WHERE id=? COLLATE BINARY", id).SingleOrDefault();
            if (saved is null || saved["name"] as string != name
                || saved["actor_user_id"] as string != actor.UserId
                || saved["actor_auth_version"] is not long version || version != actor.AuthVersion
                || saved["protected_key"] as string != protectedKey || saved["revoked_ms"] is not null)
                throw new InvalidOperationException();
            // The only serialization surface containing the token. Never log this object.
            return new { id, name, token = id + "." + Convert.ToHexString(key).ToLowerInvariant(),
                actorUserId = actor.UserId, actorAuthVersion = actor.AuthVersion, scope = "read" };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    internal object List(HttpContext context) => store.Db.Read(() =>
    {
        var actor = RequireBrowser(context);
        // Explicit metadata projection: ciphertext never enters the response DTO.
        var rows = store.Db.Query("SELECT id,name,actor_user_id,actor_auth_version,scope,created_ms,revoked_ms FROM api_credentials WHERE actor_user_id=? COLLATE BINARY ORDER BY created_ms,id COLLATE BINARY LIMIT 32", actor.UserId);
        return (object)new { items = rows.Select(row => new
        {
            id = (string)row["id"]!, name = (string)row["name"]!,
            actorUserId = (string)row["actor_user_id"]!, actorAuthVersion = (long)row["actor_auth_version"]!,
            scope = (string)row["scope"]!, createdMs = (long)row["created_ms"]!, revokedMs = row["revoked_ms"] as long?
        }).ToArray() };
    });

    internal void Revoke(HttpContext context, string id)
    {
        var actorId = store.Db.Transaction(() =>
        {
            var actor = RequireBrowser(context);
            var existing = store.Db.Query("SELECT id FROM api_credentials WHERE id=? COLLATE BINARY AND actor_user_id=? COLLATE BINARY", id, actor.UserId).SingleOrDefault();
            if (existing is null) throw new LibraryCommandRefusal(404, "api-credential-not-found");
            context.RequestAborted.ThrowIfCancellationRequested();
            store.Db.Execute("UPDATE api_credentials SET revoked_ms=COALESCE(revoked_ms,?) WHERE id=? COLLATE BINARY AND actor_user_id=? COLLATE BINARY",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id, actor.UserId);
            return actor.UserId;
        });
        // Read back after FULL-durability COMMIT. Never retry an uncertain write.
        var saved = store.Db.Query("SELECT revoked_ms FROM api_credentials WHERE id=? COLLATE BINARY AND actor_user_id=? COLLATE BINARY", id, actorId).SingleOrDefault();
        if (saved is null || saved["revoked_ms"] is not long) throw new InvalidOperationException();
    }

    internal MachineControlActor RequireBrowser(HttpContext context)
    {
        if (!context.Request.IsHttps || !ProxyOrigin.IsTrustedPublicProxy(context))
            throw new LibraryCommandRefusal(403, "api-credential-https-required");
        if (context.Request.Headers.ContainsKey("Authorization")
            || context.Request.Headers.Keys.Any(name => name.StartsWith("X-DVR-API-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-DVR-MCP-", StringComparison.OrdinalIgnoreCase)))
            throw new LibraryCommandRefusal(403, "api-credential-browser-required");
        if (!context.Items.TryGetValue(typeof(SessionAuth), out var value) || value is not SessionAuth session)
            throw new LibraryCommandRefusal(401, "authentication-required");
        var token = ExactCookie(context, "dvr_session");
        var csrf = ExactCookie(context, "dvr_csrf");
        if (token is null || csrf is null)
            throw new LibraryCommandRefusal(401, "authentication-required");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var row = store.Db.Query("""
            SELECT u.id,u.auth_version FROM sessions s JOIN users u ON u.id=s.user_id COLLATE BINARY
            WHERE s.id=? COLLATE BINARY AND s.user_id=? COLLATE BINARY AND s.token_hash=?
              AND s.csrf_hash=? AND s.revoked_ms IS NULL AND s.idle_expires_ms>? AND s.absolute_expires_ms>?
            """, session.Id, session.UserId, SecretHash.Token(token), SecretHash.Token(csrf), now, now).SingleOrDefault();
        if (row is null || row["id"] is not string id || id != session.UserId
            || !LocalMcpControlService.LiteralId(id) || row["auth_version"] is not long version || version <= 0)
            throw new LibraryCommandRefusal(401, "authentication-required");
        return new MachineControlActor(id, version);
    }

    private static string? ExactCookie(HttpContext context, string name)
    {
        string? found = null;
        var count = 0;
        foreach (var header in context.Request.Headers.Cookie)
            foreach (var part in (header ?? "").Split(';'))
            {
                var separator = part.IndexOf('=');
                var cookieName = (separator < 0 ? part : part[..separator]).Trim();
                if (!cookieName.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (separator < 0 || cookieName != name) return null;
                count++;
                found = part[(separator + 1)..].Trim();
            }
        return count == 1 && !string.IsNullOrEmpty(found)
            && context.Request.Cookies[name] == found ? found : null;
    }
}

internal sealed record ApiCredentialRequestContext(string CredentialId, MachineControlActor Actor)
{
    internal static ApiCredentialRequestContext? From(HttpContext context) =>
        context.Items.TryGetValue(typeof(ApiCredentialRequestContext), out var value)
            ? value as ApiCredentialRequestContext : null;

    internal static bool IsReadRoute(string? path) => path is
        "/api/local-mcp/v1/control/capabilities" or
        "/api/local-mcp/v1/control/health" or
        "/api/local-mcp/v1/control/settings" or
        "/api/local-mcp/v1/control/jobs" or
        "/api/local-mcp/v1/control/recordings";
}

internal sealed class ApiCredentialLease(string id, MachineControlActor actor, byte[] key) : IDisposable
{
    internal string Id { get; } = id;
    internal MachineControlActor Actor { get; } = actor;
    private bool disposed;

    // Reuse the existing framing; replace only the domain and insert the ID.
    internal byte[] Mac(params string[] fields)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (fields.Length < 2 || fields[0] != "dvr-mcp-v1") throw new InvalidOperationException();
        var bound = new string[fields.Length + 1];
        bound[0] = "dvr-api-credential-v1";
        bound[1] = fields[1];
        bound[2] = Id;
        Array.Copy(fields, 2, bound, 3, fields.Length - 2);
        return LocalMcpCredential.MacWithKey(key, bound);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(key);
    }
}
