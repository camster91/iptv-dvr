using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Dvr.Host;

internal sealed record MachineControlActor(string UserId, long AuthVersion)
{
    internal void RequireCurrent(DvrStore store)
    {
        var row = store.Db.Query("SELECT id,auth_version FROM users WHERE id=? COLLATE BINARY", UserId).SingleOrDefault();
        if (row is null || row["id"] is not string id || !string.Equals(id, UserId, StringComparison.Ordinal)
            || row["auth_version"] is not long version || version != AuthVersion)
            throw new LibraryCommandRefusal(403, "machine-actor-revoked");
    }
}

// Called only inside the existing authenticated, signed machine dispatcher.
// This grant never supplies a browser session or authorizes legacy routes.
internal sealed class LocalMcpControlService
{
    private const string Prefix = "/api/local-mcp/v1/control";
    private readonly DvrStore store;
    private readonly StorageGate storage;
    private readonly MachineControlActor? actor;
    internal MachineControlActor? AutomaticRefreshActor => actor;

    public LocalMcpControlService(DvrStore store, StorageGate storage, IConfiguration configuration)
    {
        this.store = store;
        this.storage = storage;
        actor = ConfiguredActor(configuration);
    }

    internal async Task<bool> TryHandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var rawPath = raw?.Split('?', 2)[0];
        var ownsPath = path.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase)
            || rawPath == Prefix || (rawPath?.StartsWith(Prefix + "/", StringComparison.Ordinal) ?? false);
        if (!ownsPath) return false;
        var requestGrant = ApiCredentialRequestContext.From(context);
        // A per-request actor is never substituted with the configured legacy actor.
        var actor = requestGrant is null ? this.actor : requestGrant.Actor;
        if (requestGrant is not null)
        {
            if (context.Request.Method != "GET")
                return await Reject(context, 405, "machine-method-not-allowed");
            if (!ApiCredentialRequestContext.IsReadRoute(path))
                return await Reject(context, 404, "machine-route-not-found");
        }
        if (actor is null) return await Reject(context, 403, "machine-control-not-authorized");

        try
        {
            try { actor.RequireCurrent(store); }
            catch (LibraryCommandRefusal) when (requestGrant is not null)
            { return await Reject(context, 403, "api-credential-actor-revoked"); }
            if (requestGrant is null)
            {
                if (await LocalMcpPlaybackEndpoints.TryHandleAsync(context, actor)) return true;
                if (await LocalMcpProviderEndpoints.TryHandleAsync(context, actor)) return true;
                if (await LocalMcpChannelEndpoints.TryHandleAsync(context, store, actor)) return true;
                if (await LocalMcpFavoriteEndpoints.TryHandleAsync(context, store, actor)) return true;
                if (await LocalMcpSeriesEndpoints.TryHandleAsync(context, store, actor)) return true;
                if (await LocalMcpRecordingEndpoints.TryHandleAsync(context, store, actor)) return true;

                if (context.Request.Method == "POST" && path == Prefix + "/settings/storage")
                    return await HandleStorageWrite(context, raw, rawPath, path);
                if (context.Request.Method == "POST" && WriteTarget(path) is { } target)
                    return await HandleWrite(context, raw, rawPath, path, target.Id, target.Keep);
            }
            if (context.Request.Method != "GET")
                return await Reject(context, 405, "machine-method-not-allowed");
            if (context.Request.PathBase.HasValue || raw is null
                || !string.Equals(raw, path + context.Request.QueryString.Value, StringComparison.Ordinal)
                || !string.Equals(rawPath, path, StringComparison.Ordinal))
                return await Reject(context, 422, "machine-control-target-invalid");

            var operation = path switch
            {
                Prefix + "/capabilities" => "capabilities",
                Prefix + "/health" => "health",
                Prefix + "/settings" => "settings",
                Prefix + "/jobs" => "jobs",
                Prefix + "/recordings" => "recordings",
                _ => null
            };
            if (operation is null) return await Reject(context, 404, "machine-route-not-found");
            var query = context.Request.Query;
            if (operation == "capabilities")
            {
                if (context.Request.QueryString.HasValue)
                    return await Reject(context, 422, "machine-control-query-invalid");
                await context.Response.WriteAsJsonAsync(new
                {
                    scope = requestGrant is null ? "full" : "read", actorUserId = actor.UserId, actorAuthVersion = actor.AuthVersion,
                    operations = requestGrant is not null
                        ? new[] { "capabilities", "health", "settings", "jobs", "recordings" }
                        : new[] { "capabilities", "health", "settings", "jobs", "recordings", "recording_keep", "job_cancel", "storage_policy", "recording_readiness", "recording_intent_commit", "recording_intent_read", "channel_catalogue", "channel_update", "refresh-provider", "list_providers", "get_provider", "update_provider", "create_provider", "favorite_list", "favorite_read", "favorite_set", "playback_lease_create", "playback_lease_read", "playback_lease_renew", "playback_lease_release" },
                    activeStop = false, seriesAutomation = false
                }, context.RequestAborted);
                return true;
            }

            if (!query.TryGetValue("expectedActorUserId", out var expected)
                || expected.Count != 1 || !LiteralId(expected[0]))
                return await Reject(context, 422, "machine-actor-required");
            if (!string.Equals(expected[0], actor.UserId, StringComparison.Ordinal))
                return await Reject(context, 409, "machine-actor-changed");

            var paged = operation is "jobs" or "recordings";
            foreach (var pair in query)
                if (pair.Value.Count != 1 || (pair.Key != "expectedActorUserId"
                    && (!paged || pair.Key is not ("limit" or "cursor"))))
                    return await Reject(context, 422, "machine-control-query-invalid");

            // Accept only literal canonical parameter names and values. This also
            // rejects percent-encoded aliases, empty components and duplicate keys.
            var text = context.Request.QueryString.Value;
            if (text is null || text.Length < 2)
                return await Reject(context, 422, "machine-control-query-invalid");
            var components = text[1..].Split('&');
            if (components.Length != query.Count)
                return await Reject(context, 422, "machine-control-query-invalid");
            foreach (var component in components)
            {
                var equals = component.IndexOf('=');
                if (equals < 1 || !query.TryGetValue(component[..equals], out var value)
                    || value.Count != 1 || !string.Equals(component[(equals + 1)..], value[0], StringComparison.Ordinal))
                    return await Reject(context, 422, "machine-control-query-invalid");
            }

            var limit = 40;
            if (query.TryGetValue("limit", out var limitValue)
                && (!int.TryParse(limitValue[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                    || limit is < 1 or > 40
                    || limitValue[0] != limit.ToString(CultureInfo.InvariantCulture)))
                return await Reject(context, 422, "machine-control-query-invalid");
            string? cursor = null;
            if (query.TryGetValue("cursor", out var cursorValue))
            {
                cursor = cursorValue[0];
                if (!LiteralId(cursor)) return await Reject(context, 422, "machine-control-query-invalid");
            }

            object result = operation switch
            {
                "health" => ControlReadModels.Health(store, storage, context.RequestServices.GetRequiredService<IConfiguration>()),
                "settings" => ControlReadModels.Settings(store, storage),
                "jobs" => ControlReadProjections.Jobs(store, limit, cursor),
                "recordings" => ControlReadProjections.Recordings(store, limit, cursor),
                _ => throw new InvalidOperationException()
            };
            await context.Response.WriteAsJsonAsync(result, context.RequestAborted);
            return true;
        }
        catch (LibraryCommandRefusal refusal)
        {
            return await Reject(context, refusal.Status, refusal.Code);
        }
        catch (InvalidOperationException)
        {
            return await Reject(context, 409, "machine-control-read-unavailable");
        }
    }

    private static (string Id, bool Keep)? WriteTarget(string path)
    {
        var parts = path.Split('/');
        if (parts.Length != 8 || string.Join('/', parts.Take(5)) != Prefix || !LiteralId(parts[6])) return null;
        return (parts[5], parts[7]) switch
        {
            ("recordings", "keep") => (parts[6], true),
            ("jobs", "cancel") => (parts[6], false),
            _ => null
        };
    }

    private async Task<bool> HandleWrite(HttpContext context, string? raw, string? rawPath, string path, string id, bool keepOperation)
    {
        if (context.Request.PathBase.HasValue || raw is null
            || !string.Equals(raw, path, StringComparison.Ordinal)
            || !string.Equals(rawPath, path, StringComparison.Ordinal)
            || context.Request.QueryString.HasValue)
            return await Reject(context, 422, "machine-control-target-invalid");
        if (!string.Equals(context.Request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
            return await Reject(context, 422, "machine-control-body-invalid");

        string expectedActor;
        long recordingVersion;
        long jobVersion = 0;
        bool keep = false;
        try
        {
            if (context.Request.ContentLength is > 4096) throw new JsonException();
            var bytes = new byte[4097];
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await context.Request.Body.ReadAsync(bytes.AsMemory(length), context.RequestAborted);
                if (count == 0) break;
                length += count;
            }
            if (length is 0 or > 4096) throw new JsonException();
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!fields.TryAdd(property.Name, property.Value)) throw new JsonException();
            var names = keepOperation
                ? new[] { "expectedActorUserId", "expectedRecordingVersion", "keep" }
                : new[] { "expectedActorUserId", "expectedJobVersion", "expectedRecordingVersion" };
            if (fields.Count != names.Length || names.Any(name => !fields.ContainsKey(name))) throw new JsonException();
            var actorField = fields["expectedActorUserId"];
            if (actorField.ValueKind != JsonValueKind.String || !LiteralId(actorField.GetString())) throw new JsonException();
            expectedActor = actorField.GetString()!;
            recordingVersion = PositiveInteger(fields["expectedRecordingVersion"]);
            if (keepOperation)
            {
                var flag = fields["keep"];
                if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException();
                keep = flag.GetBoolean();
            }
            else jobVersion = PositiveInteger(fields["expectedJobVersion"]);
        }
        catch (Exception error) when (error is JsonException or IOException or BadHttpRequestException)
        {
            return await Reject(context, 422, "machine-control-body-invalid");
        }
        if (!string.Equals(expectedActor, actor!.UserId, StringComparison.Ordinal))
            return await Reject(context, 409, "machine-actor-changed");

        object receipt;
        try
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            var commands = context.RequestServices.GetRequiredService<RecordingLibraryCommands>();
            receipt = keepOperation
                ? (object)commands.MachineKeep(actor, id, recordingVersion, keep)
                : commands.MachineCancel(actor, id, jobVersion, recordingVersion);
        }
        catch (LibraryCommandRefusal refusal)
        {
            return await Reject(context, refusal.Status, refusal.Code);
        }
        catch (LibraryCommandOutcomeUnknown)
        {
            return await Reject(context, 503, "machine-command-outcome-unknown");
        }
        // Receipt was captured under the publishing transaction. No database
        // access or cancellation check follows COMMIT, and no retry is attempted.
        await context.Response.WriteAsJsonAsync(receipt, CancellationToken.None);
        return true;
    }

    private async Task<bool> HandleStorageWrite(HttpContext context, string? raw, string? rawPath, string path)
    {
        if (context.Request.PathBase.HasValue || raw is null
            || !string.Equals(raw, path, StringComparison.Ordinal)
            || !string.Equals(rawPath, path, StringComparison.Ordinal)
            || context.Request.QueryString.HasValue)
            return await Reject(context, 422, "machine-control-target-invalid");
        if (!string.Equals(context.Request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
            return await Reject(context, 422, "machine-control-body-invalid");

        string expectedActor;
        string expectedRoot;
        long expectedVersion;
        long reserve;
        long quota;
        try
        {
            if (context.Request.ContentLength is > 4096) throw new JsonException();
            var bytes = new byte[4097];
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await context.Request.Body.ReadAsync(bytes.AsMemory(length), context.RequestAborted);
                if (count == 0) break;
                length += count;
            }
            if (length is 0 or > 4096) throw new JsonException();
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!fields.TryAdd(property.Name, property.Value)) throw new JsonException();
            var names = new[] { "expectedActorUserId", "expectedSettingsVersion", "expectedStorageRoot", "freeSpaceReserveBytes", "quotaBytes", "approveStorageRoot", "approveStoragePolicy" };
            if (fields.Count != names.Length || names.Any(name => !fields.ContainsKey(name))) throw new JsonException();
            if (fields["expectedActorUserId"].ValueKind != JsonValueKind.String
                || !LiteralId(fields["expectedActorUserId"].GetString())
                || fields["expectedStorageRoot"].ValueKind != JsonValueKind.String
                || fields["approveStorageRoot"].ValueKind != JsonValueKind.True
                || fields["approveStoragePolicy"].ValueKind != JsonValueKind.True)
                throw new JsonException();
            expectedActor = fields["expectedActorUserId"].GetString()!;
            expectedRoot = fields["expectedStorageRoot"].GetString()!;
            expectedVersion = PositiveInteger(fields["expectedSettingsVersion"]);
            reserve = PositiveInteger(fields["freeSpaceReserveBytes"]);
            quota = PositiveInteger(fields["quotaBytes"]);
            if (quota <= reserve) throw new JsonException();
        }
        catch (Exception error) when (error is JsonException or IOException or BadHttpRequestException)
        {
            return await Reject(context, 422, "machine-control-body-invalid");
        }
        catch (OperationCanceledException)
        {
            return await Reject(context, 503, "storage-command-cancelled");
        }
        if (!string.Equals(expectedActor, actor!.UserId, StringComparison.Ordinal))
            return await Reject(context, 409, "machine-actor-changed");

        StoragePolicyReceipt receipt;
        try
        {
            receipt = context.RequestServices.GetRequiredService<StoragePolicyCommands>()
                .ExplicitMachineUpdate(actor, expectedActor, expectedVersion, expectedRoot,
                    reserve, quota, true, true, context.RequestAborted);
        }
        catch (StoragePolicyRefusal refusal)
        {
            return await Reject(context, refusal.Status, refusal.Code);
        }
        catch (LibraryCommandRefusal refusal)
        {
            return await Reject(context, refusal.Status, refusal.Code);
        }
        catch (StoragePolicyOutcomeUnknown)
        {
            return await Reject(context, 503, "storage-command-outcome-unknown");
        }
        // Receipt is captured before COMMIT. Never query or retry after publishing.
        await context.Response.WriteAsJsonAsync(receipt, CancellationToken.None);
        return true;
    }

    internal static MachineControlActor? ConfiguredActor(IConfiguration configuration)
    {
        var id = configuration["Dvr:LocalMcpActorUserId"];
        var version = configuration["Dvr:LocalMcpActorAuthVersion"];
        return configuration["Dvr:LocalMcpScope"] == "full" && LiteralId(id)
            && long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? new MachineControlActor(id!, parsed) : null;
    }

    internal static long PositiveInteger(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Number) throw new JsonException();
        var text = element.GetRawText();
        if (text.Length == 0 || text.Any(c => c is < '0' or > '9')
            || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
            throw new JsonException();
        return value;
    }

    internal static bool LiteralId(string? value) => value is { Length: > 0 and <= 256 }
        && value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.' or '~');
    private static async Task<bool> Reject(HttpContext context, int status, string code)
    {
        await LocalMcpAuthentication.Error(context, status, code);
        return true;
    }
}
