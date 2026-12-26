using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Dvr.Host;

internal static class LocalMcpProviderEndpoints
{
    private const string Root = "/api/local-mcp/v1/control/providers";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task<bool> TryHandleAsync(HttpContext context, MachineControlActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var request = context.Request;
        var path = request.Path.Value ?? "";
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var rawPath = raw?.Split('?', 2)[0];
        if (!Owns(path) && !Owns(rawPath)) return false;
        if (path == Root || (path.StartsWith(Root + "/", StringComparison.Ordinal)
            && path[(Root.Length + 1)..].IndexOf('/') < 0))
            return await HandleAdministrationAsync(context, actor, path, raw, rawPath);
        var parts = path.Split('/');
        if (request.PathBase.HasValue || request.QueryString.HasValue || raw != path
            || parts.Length != 8 || string.Join('/', parts.Take(6)) != Root
            || parts[7] != "refresh" || !LocalMcpMetadataService.ValidSourceId(parts[6]))
            return await Reject(context, 422, "machine-control-target-invalid");
        if (request.Method != "POST")
            return await Reject(context, 405, "machine-method-not-allowed");

        string expectedActor;
        long expectedVersion;
        try
        {
            if (!string.Equals(request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase)
                || request.ContentLength is > 4096) throw new JsonException();
            var bytes = new byte[4097];
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await request.Body.ReadAsync(bytes.AsMemory(length), context.RequestAborted);
                if (count == 0) break;
                length += count;
            }
            if (length is 0 or > 4096) throw new JsonException();
            using var document = ParseBody(bytes.AsMemory(0, length));
            var actorField = document.RootElement.GetProperty("expectedActorUserId");
            if (actorField.ValueKind != JsonValueKind.String) throw new JsonException();
            expectedActor = actorField.GetString() ?? throw new JsonException();
            if (!LocalMcpControlService.LiteralId(expectedActor)
                || actorField.GetRawText() != "\"" + expectedActor + "\"") throw new JsonException();
            expectedVersion = LocalMcpControlService.PositiveInteger(
                document.RootElement.GetProperty("expectedSourceVersion"));
        }
        catch (Exception error) when (error is JsonException or IOException or BadHttpRequestException or ArgumentException or InvalidOperationException)
        {
            return await Reject(context, 422, "machine-control-body-invalid");
        }
        catch (OperationCanceledException)
        {
            return await Reject(context, 408, "metadata-refresh-cancelled");
        }
        if (!string.Equals(expectedActor, actor.UserId, StringComparison.Ordinal))
            return await Reject(context, 409, "machine-actor-changed");

        LocalMcpImportReceipt receipt;
        try
        {
            receipt = await context.RequestServices.GetRequiredService<LocalMcpMetadataService>()
                .RefreshForMachineActorAsync(actor, parts[6], expectedVersion, context.RequestAborted);
        }
        catch (LibraryCommandRefusal refusal)
        {
            return await Reject(context, refusal.Status, refusal.Code);
        }
        catch (LibraryCommandOutcomeUnknown)
        {
            return await Reject(context, 503, "machine-command-outcome-unknown");
        }
        catch (LocalMcpMetadataException refusal)
        {
            return await Reject(context, refusal.Status, refusal.Code);
        }
        await context.Response.WriteAsJsonAsync(receipt, CancellationToken.None);
        return true;
    }

    private static JsonDocument ParseBody(ReadOnlyMemory<byte> bytes, string[]? names = null)
    {
        names ??= ["expectedActorUserId", "expectedSourceVersion"];
        _ = Utf8.GetString(bytes.Span);
        var reader = new Utf8JsonReader(bytes.Span, new JsonReaderOptions { MaxDepth = 3 });
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            if (reader.CurrentDepth != 1 || reader.ValueIsEscaped) throw new JsonException();
            var name = reader.GetString()!;
            if (!names.Contains(name, StringComparer.Ordinal) || !seen.Add(name))
                throw new JsonException();
        }
        if (seen.Count != names.Length) throw new JsonException();
        var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw new JsonException();
    }

    private const string ProviderColumns = "id,name,enabled,version,last_import_ms,playlist_ref IS NOT NULL AS playlist_configured,epg_ref IS NOT NULL AS epg_configured";
    private static readonly string[] UpdateNames =
        ["expectedActorUserId", "expectedSourceVersion", "name", "enabled", "clearPlaylist", "clearEpg"];

    private static async Task<bool> HandleAdministrationAsync(HttpContext context,
        MachineControlActor actor, string path, string? raw, string? rawPath)
    {
        var request = context.Request;
        if (request.PathBase.HasValue || raw is null || rawPath != path
            || raw != path + request.QueryString.Value || path.Contains('%'))
            return await Reject(context, 422, "machine-control-target-invalid");

        if (path == Root)
        {
            if (request.Method == "POST")
                return await HandleCreateAsync(context, actor);
            if (request.Method != "GET")
                return await Reject(context, 405, "machine-method-not-allowed");
            string expectedActor;
            string? after;
            try { (expectedActor, after) = ParseAdminQuery(request, true); }
            catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
            { return await Reject(context, 422, "machine-control-query-invalid"); }
            if (expectedActor != actor.UserId)
                return await Reject(context, 409, "machine-actor-changed");

            object page;
            try
            {
                var store = context.RequestServices.GetRequiredService<DvrStore>();
                page = store.Db.Transaction<object>(() =>
                {
                    actor.RequireCurrent(store);
                    const string Supported = "typeof(id)='text' AND length(id) BETWEEN 1 AND 128 AND id NOT GLOB '*[^A-Za-z0-9_-]*'";
                    var rows = store.Db.Query("SELECT " + ProviderColumns
                        + " FROM sources WHERE " + Supported
                        + " AND (? IS NULL OR id COLLATE BINARY > ?) ORDER BY id COLLATE BINARY LIMIT 41",
                        after, after);
                    var unsupportedIds = (long)store.Db.Query("SELECT COUNT(*) AS n FROM sources WHERE NOT ("
                        + Supported + ") OR id IS NULL").Single()["n"]!;
                    if (rows.Any(row => row["id"] is not string id
                        || !LocalMcpMetadataService.ValidSourceId(id)))
                        throw new InvalidOperationException();
                    var items = rows.Take(40).Select(ProviderReceipt).ToArray();
                    return new
                    {
                        items,
                        nextAfter = rows.Count > 40 ? (string)rows[39]["id"]! : null,
                        unsupportedIds
                    };
                });
            }
            catch (LibraryCommandRefusal refusal)
            { return await Reject(context, refusal.Status, refusal.Code); }
            catch (LibraryCommandOutcomeUnknown)
            { return await Reject(context, 503, "machine-control-read-unavailable"); }
            catch (Exception error) when (error is InvalidOperationException or InvalidCastException
                or IOException or OverflowException or OperationCanceledException)
            { return await Reject(context, 503, "machine-control-read-unavailable"); }
            await context.Response.WriteAsJsonAsync(page, CancellationToken.None);
            return true;
        }

        var id = path[(Root.Length + 1)..];
        if (!LocalMcpMetadataService.ValidSourceId(id))
            return await Reject(context, 422, "machine-control-target-invalid");
        if (request.Method == "GET")
        {
            string expectedActor;
            try { (expectedActor, _) = ParseAdminQuery(request, false); }
            catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
            { return await Reject(context, 422, "machine-control-query-invalid"); }
            if (expectedActor != actor.UserId)
                return await Reject(context, 409, "machine-actor-changed");
            object item;
            try
            {
                var store = context.RequestServices.GetRequiredService<DvrStore>();
                item = store.Db.Transaction<object>(() =>
                {
                    actor.RequireCurrent(store);
                    var row = store.Db.Query("SELECT " + ProviderColumns
                        + " FROM sources WHERE id=? COLLATE BINARY", id).SingleOrDefault();
                    if (row is null) throw new LibraryCommandRefusal(404, "provider-not-found");
                    return ProviderReceipt(row);
                });
            }
            catch (LibraryCommandRefusal refusal)
            { return await Reject(context, refusal.Status, refusal.Code); }
            catch (LibraryCommandOutcomeUnknown)
            { return await Reject(context, 503, "machine-control-read-unavailable"); }
            catch (Exception error) when (error is InvalidOperationException or InvalidCastException
                or IOException or OverflowException or OperationCanceledException)
            { return await Reject(context, 503, "machine-control-read-unavailable"); }
            await context.Response.WriteAsJsonAsync(item, CancellationToken.None);
            return true;
        }
        if (request.Method != "POST")
            return await Reject(context, 405, "machine-method-not-allowed");
        if (request.QueryString.HasValue)
            return await Reject(context, 422, "machine-control-target-invalid");

        string commandActor;
        long expectedVersion;
        string name;
        bool enabled, clearPlaylist, clearEpg;
        try
        {
            if (!string.Equals(request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase)
                || request.ContentLength is > 4096) throw new JsonException();
            var bytes = new byte[4097];
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await request.Body.ReadAsync(bytes.AsMemory(length), context.RequestAborted);
                if (count == 0) break;
                length += count;
            }
            if (length is 0 or > 4096) throw new JsonException();
            using var document = ParseBody(bytes.AsMemory(0, length), UpdateNames);
            var root = document.RootElement;
            var actorField = root.GetProperty("expectedActorUserId");
            if (actorField.ValueKind != JsonValueKind.String) throw new JsonException();
            commandActor = actorField.GetString() ?? throw new JsonException();
            if (!LocalMcpControlService.LiteralId(commandActor)
                || actorField.GetRawText() != "\"" + commandActor + "\"") throw new JsonException();
            expectedVersion = LocalMcpControlService.PositiveInteger(root.GetProperty("expectedSourceVersion"));
            var nameField = root.GetProperty("name");
            if (nameField.ValueKind != JsonValueKind.String) throw new JsonException();
            name = nameField.GetString() ?? throw new JsonException();
            if (name.Length is < 1 or > 100 || name.Any(char.IsControl)
                || Utf8.GetByteCount(name) > 400) throw new JsonException();
            enabled = Boolean(root, "enabled");
            clearPlaylist = Boolean(root, "clearPlaylist");
            clearEpg = Boolean(root, "clearEpg");
        }
        catch (Exception error) when (error is JsonException or IOException or BadHttpRequestException
            or ArgumentException or InvalidOperationException)
        { return await Reject(context, 422, "machine-control-body-invalid"); }
        catch (OperationCanceledException)
        { return await Reject(context, 408, "provider-command-cancelled"); }
        if (commandActor != actor.UserId)
            return await Reject(context, 409, "machine-actor-changed");
        if (expectedVersion == long.MaxValue)
            return await Reject(context, 422, "provider-version-invalid");

        object receipt;
        var transactionStarted = false;
        try
        {
            var store = context.RequestServices.GetRequiredService<DvrStore>();
            context.RequestAborted.ThrowIfCancellationRequested();
            bool exists;
            try
            {
                exists = store.Db.Query("SELECT 1 FROM sources WHERE id=? COLLATE BINARY", id).Count != 0;
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or InvalidCastException)
            { return await Reject(context, 503, "machine-control-read-unavailable"); }
            catch (OperationCanceledException)
            { return await Reject(context, 408, "provider-command-cancelled"); }
            if (!exists)
                throw new LibraryCommandRefusal(404, "provider-not-found");
            using var gate = await store.LockSourceAsync(id, context.RequestAborted);
            context.RequestAborted.ThrowIfCancellationRequested();
            transactionStarted = true;
            receipt = store.Db.Transaction<object>(() =>
            {
                actor.RequireCurrent(store);
                var row = store.Db.Query("SELECT " + ProviderColumns + " FROM sources WHERE id=? COLLATE BINARY", id).SingleOrDefault();
                if (row is null) throw new LibraryCommandRefusal(404, "provider-not-found");
                if ((long)row["version"]! != expectedVersion)
                    throw new LibraryCommandRefusal(409, "provider-version-changed");
                var nextVersion = checked(expectedVersion + 1);
                if (store.Db.Execute("UPDATE sources SET name=?,enabled=?,playlist_ref=CASE WHEN ? THEN NULL ELSE playlist_ref END,epg_ref=CASE WHEN ? THEN NULL ELSE epg_ref END,version=? WHERE id=? COLLATE BINARY AND version=?",
                    name, enabled, clearPlaylist, clearEpg, nextVersion, id, expectedVersion) != 1)
                    throw new LibraryCommandRefusal(409, "provider-version-changed");
                var updated = store.Db.Query("SELECT " + ProviderColumns + " FROM sources WHERE id=? COLLATE BINARY", id).Single();
                return ProviderReceipt(updated);
            });
        }
        catch (LibraryCommandRefusal refusal)
        { return await Reject(context, refusal.Status, refusal.Code); }
        catch (LibraryCommandOutcomeUnknown)
        { return await Reject(context, 503, "machine-command-outcome-unknown"); }
        catch (OperationCanceledException)
        {
            return await Reject(context, transactionStarted ? 503 : 408,
                transactionStarted ? "machine-command-outcome-unknown" : "provider-command-cancelled");
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidCastException or IOException or OverflowException)
        { return await Reject(context, 503, "machine-command-outcome-unknown"); }
        // Captured under the transaction; no SQL, cleanup or cancellation check after COMMIT.
        await context.Response.WriteAsJsonAsync(receipt, CancellationToken.None);
        return true;
    }

    private static async Task<bool> HandleCreateAsync(HttpContext context, MachineControlActor actor)
    {
        var request = context.Request;
        if (request.QueryString.HasValue)
            return await Reject(context, 422, "machine-control-target-invalid");

        string commandActor;
        string newSourceId;
        string name;
        bool enabled;
        try
        {
            if (!string.Equals(request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase)
                || request.ContentLength is > 4096) throw new JsonException();
            var bytes = new byte[4097];
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await request.Body.ReadAsync(bytes.AsMemory(length), context.RequestAborted);
                if (count == 0) break;
                length += count;
            }
            if (length is 0 or > 4096) throw new JsonException();
            using var document = ParseBody(bytes.AsMemory(0, length),
                ["expectedActorUserId", "newSourceId", "expectedAbsent", "name", "enabled"]);
            var root = document.RootElement;
            var actorField = root.GetProperty("expectedActorUserId");
            if (actorField.ValueKind != JsonValueKind.String) throw new JsonException();
            commandActor = actorField.GetString() ?? throw new JsonException();
            if (!LocalMcpControlService.LiteralId(commandActor)
                || actorField.GetRawText() != "\"" + commandActor + "\"") throw new JsonException();
            var idField = root.GetProperty("newSourceId");
            if (idField.ValueKind != JsonValueKind.String) throw new JsonException();
            newSourceId = idField.GetString() ?? throw new JsonException();
            if (!LocalMcpMetadataService.ValidSourceId(newSourceId)
                || idField.GetRawText() != "\"" + newSourceId + "\"") throw new JsonException();
            if (root.GetProperty("expectedAbsent").ValueKind != JsonValueKind.True)
                throw new JsonException();
            var nameField = root.GetProperty("name");
            if (nameField.ValueKind != JsonValueKind.String) throw new JsonException();
            name = nameField.GetString() ?? throw new JsonException();
            if (name.Length is < 1 or > 100 || name.Any(char.IsControl)
                || Utf8.GetByteCount(name) > 400) throw new JsonException();
            enabled = Boolean(root, "enabled");
        }
        catch (Exception error) when (error is JsonException or IOException or BadHttpRequestException
            or ArgumentException or InvalidOperationException)
        { return await Reject(context, 422, "machine-control-body-invalid"); }
        catch (OperationCanceledException)
        { return await Reject(context, 408, "provider-command-cancelled"); }
        if (commandActor != actor.UserId)
            return await Reject(context, 409, "machine-actor-changed");

        object receipt;
        var transactionStarted = false;
        try
        {
            var store = context.RequestServices.GetRequiredService<DvrStore>();
            context.RequestAborted.ThrowIfCancellationRequested();
            long sourceCount;
            try
            {
                sourceCount = (long)store.Db.Query("SELECT COUNT(*) AS n FROM sources").Single()["n"]!;
            }
            catch (LibraryCommandOutcomeUnknown)
            { return await Reject(context, 503, "machine-control-read-unavailable"); }
            catch (Exception error) when (error is InvalidOperationException or InvalidCastException
                or IOException or OverflowException)
            { return await Reject(context, 503, "machine-control-read-unavailable"); }
            catch (OperationCanceledException)
            { return await Reject(context, 408, "provider-command-cancelled"); }
            context.RequestAborted.ThrowIfCancellationRequested();
            if (sourceCount >= 40)
                throw new LibraryCommandRefusal(409, "provider-limit-reached");
            using var gate = await store.LockSourceAsync(newSourceId, context.RequestAborted);
            context.RequestAborted.ThrowIfCancellationRequested();
            transactionStarted = true;
            receipt = store.Db.Transaction<object>(() =>
            {
                actor.RequireCurrent(store);
                if (store.Db.Query("SELECT 1 FROM sources WHERE id=? COLLATE BINARY", newSourceId).Count != 0)
                    throw new LibraryCommandRefusal(409, "provider-already-exists");
                if ((long)store.Db.Query("SELECT COUNT(*) AS n FROM sources").Single()["n"]! >= 40)
                    throw new LibraryCommandRefusal(409, "provider-limit-reached");
                if (store.Db.Execute("INSERT INTO sources(id,name,playlist_ref,epg_ref,enabled,version) VALUES(?,?,NULL,NULL,?,1)",
                    newSourceId, name, enabled) != 1)
                    throw new InvalidOperationException();
                var created = store.Db.Query("SELECT " + ProviderColumns
                    + " FROM sources WHERE id=? COLLATE BINARY", newSourceId).Single();
                return ProviderReceipt(created);
            });
        }
        catch (LibraryCommandRefusal refusal)
        { return await Reject(context, refusal.Status, refusal.Code); }
        catch (LibraryCommandOutcomeUnknown)
        { return await Reject(context, 503, "machine-command-outcome-unknown"); }
        catch (OperationCanceledException)
        {
            return await Reject(context, transactionStarted ? 503 : 408,
                transactionStarted ? "machine-command-outcome-unknown" : "provider-command-cancelled");
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidCastException or IOException or OverflowException)
        { return await Reject(context, 503, "machine-command-outcome-unknown"); }
        // Captured under the transaction; no SQL, cleanup or cancellation check after COMMIT.
        context.Response.StatusCode = 201;
        await context.Response.WriteAsJsonAsync(receipt, CancellationToken.None);
        return true;
    }

    private static (string Actor, string? After) ParseAdminQuery(HttpRequest request, bool allowAfter)
    {
        const string prefix = "?expectedActorUserId=";
        var raw = request.QueryString.Value;
        if (raw is null || !raw.StartsWith(prefix, StringComparison.Ordinal)
            || raw.Contains('%')) throw new JsonException();
        var components = raw[prefix.Length..].Split('&');
        if (components.Length != 1 && (!allowAfter || components.Length != 2))
            throw new JsonException();
        var actor = components[0];
        if (!LocalMcpControlService.LiteralId(actor)) throw new JsonException();
        string? after = null;
        if (components.Length == 2)
        {
            if (!components[1].StartsWith("after=", StringComparison.Ordinal)) throw new JsonException();
            after = components[1][6..];
            if (!LocalMcpMetadataService.ValidSourceId(after)) throw new JsonException();
        }
        var query = request.Query;
        if (query.Count != components.Length
            || !query.TryGetValue("expectedActorUserId", out var values)
            || values.Count != 1 || values[0] != actor) throw new JsonException();
        if (after is not null && (!query.TryGetValue("after", out var cursors)
            || cursors.Count != 1 || cursors[0] != after)) throw new JsonException();
        return (actor, after);
    }

    private static bool Boolean(JsonElement root, string name)
    {
        var element = root.GetProperty(name);
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException();
        return element.GetBoolean();
    }

    private static object ProviderReceipt(IReadOnlyDictionary<string, object?> row)
    {
        var playlist = (long)row["playlist_configured"]! == 1;
        var epg = (long)row["epg_configured"]! == 1;
        return new
        {
            sourceId = (string)row["id"]!,
            name = (string)row["name"]!,
            enabled = (long)row["enabled"]! == 1,
            version = (long)row["version"]!,
            lastImportMs = row["last_import_ms"] as long?,
            playlistConfigured = playlist,
            epgConfigured = epg,
            needsSecretProvisioning = !playlist || !epg
        };
    }

    private static bool Owns(string? path) => path is not null
        && (path.Equals(Root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Root + "/", StringComparison.OrdinalIgnoreCase));

    private static async Task<bool> Reject(HttpContext context, int status, string code)
    {
        await LocalMcpAuthentication.Error(context, status, code);
        return true;
    }
}
