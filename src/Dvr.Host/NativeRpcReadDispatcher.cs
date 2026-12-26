using System.Globalization;
using System.Text.Json;

namespace Dvr.Host;

internal sealed class NativeRpcReadDispatcher : IDisposable
{
    internal const int MaximumRequestBytes = 4096;
    internal const int MaximumResponseBytes = 65536;
    internal const int MaximumConcurrency = 4;
    internal const uint Success = 0;
    internal const uint AccessDenied = 5;
    internal const uint InvalidData = 13;
    internal const uint NotSupported = 50;
    internal const uint InsufficientBuffer = 122;
    internal const uint Busy = 170;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly DvrStore store;
    private readonly StorageGate storage;
    private readonly MachineControlActor actor;
    private readonly IConfiguration configuration;
    private readonly SemaphoreSlim admission = new(MaximumConcurrency, MaximumConcurrency);
    private int projectionCount;

    internal NativeRpcReadDispatcher(DvrStore store, StorageGate storage,
        MachineControlActor actor, IConfiguration configuration)
    {
        this.store = store;
        this.storage = storage;
        this.actor = actor;
        this.configuration = configuration;
    }

    internal int ProjectionCount => Volatile.Read(ref projectionCount);

    internal uint Dispatch(uint operation, ReadOnlySpan<byte> request, Span<byte> response,
        out int responseLength)
    {
        responseLength = 0;
        if (request.Length > MaximumRequestBytes) return InsufficientBuffer;
        if (operation is < 1 or > 5) return NotSupported;
        if (!admission.Wait(0)) return Busy;
        try
        {
            Dictionary<string, JsonElement> fields;
            try
            {
                using var document = JsonDocument.Parse(request.ToArray(),
                    new JsonDocumentOptions { MaxDepth = 3 });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return Error(InvalidData, "rpc-read-request-invalid", response, out responseLength);
                fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in document.RootElement.EnumerateObject())
                    if (!fields.TryAdd(property.Name, property.Value.Clone()))
                        return Error(InvalidData, "rpc-read-request-invalid", response, out responseLength);
            }
            catch (JsonException)
            {
                return Error(InvalidData, "rpc-read-request-invalid", response, out responseLength);
            }

            int limit = 40;
            string? cursor = null;
            if (operation == 1)
            {
                if (fields.Count != 0)
                    return Error(InvalidData, "rpc-read-request-invalid", response, out responseLength);
            }
            else
            {
                var valid = operation is 2 or 3
                    ? ReadActor(fields, out var expectedActor)
                    : ReadPage(fields, out expectedActor, out limit, out cursor);
                if (!valid)
                    return Error(InvalidData, "rpc-read-request-invalid", response, out responseLength);
                if (!string.Equals(expectedActor, actor.UserId, StringComparison.Ordinal))
                    return Error(AccessDenied, "machine-actor-changed", response, out responseLength);
            }

            using var activity = store.Activity.TryEnter(out var refusal);
            if (activity is null)
                return Error(Busy, refusal!.Code, response, out responseLength);

            try { actor.RequireCurrent(store); }
            catch (LibraryCommandRefusal)
            {
                return Error(AccessDenied, "machine-actor-revoked", response, out responseLength);
            }

            Interlocked.Increment(ref projectionCount);
            object projection = operation switch
            {
                1 => new
                {
                    scope = "full-read-only",
                    actorUserId = actor.UserId,
                    actorAuthVersion = actor.AuthVersion,
                    operations = new[] { "capabilities", "health", "settings", "jobs", "recordings" },
                    writes = false
                },
                2 => ControlReadModels.Health(store, storage, configuration),
                3 => ControlReadModels.Settings(store, storage),
                4 => ControlReadProjections.Jobs(store, limit, cursor),
                5 => ControlReadProjections.Recordings(store, limit, cursor),
                _ => throw new InvalidOperationException()
            };
            return Write(Success, projection, response, out responseLength);
        }
        catch (InvalidOperationException)
        {
            return Error(InvalidData, "machine-control-read-unavailable", response, out responseLength);
        }
        finally { admission.Release(); }
    }

    private static bool ReadActor(Dictionary<string, JsonElement> fields,
        out string expectedActor)
    {
        expectedActor = string.Empty;
        if (fields.Count != 1 || !fields.Remove("expectedActorUserId", out var actorField)
            || actorField.ValueKind != JsonValueKind.String
            || !LocalMcpControlService.LiteralId(actorField.GetString())) return false;
        expectedActor = actorField.GetString()!;
        return true;
    }

    private static bool ReadPage(Dictionary<string, JsonElement> fields,
        out string expectedActor, out int limit, out string? cursor)
    {
        expectedActor = string.Empty;
        limit = 40;
        cursor = null;
        if (fields.Count is < 1 or > 3 || !fields.Remove("expectedActorUserId", out var actorField)
            || actorField.ValueKind != JsonValueKind.String
            || !LocalMcpControlService.LiteralId(actorField.GetString())) return false;
        expectedActor = actorField.GetString()!;
        if (fields.Remove("limit", out var limitField))
        {
            var raw = limitField.GetRawText();
            if (limitField.ValueKind != JsonValueKind.Number || raw.Length == 0
                || raw.Any(c => c is < '0' or > '9') || !limitField.TryGetInt32(out limit)
                || limit is < 1 or > 40 || raw != limit.ToString(CultureInfo.InvariantCulture)) return false;
        }
        if (fields.Remove("cursor", out var cursorField))
        {
            if (cursorField.ValueKind != JsonValueKind.String
                || !LocalMcpControlService.LiteralId(cursorField.GetString())) return false;
            cursor = cursorField.GetString();
        }
        return fields.Count == 0;
    }

    private static uint Error(uint status, string code, Span<byte> response, out int length) =>
        Write(status, new { code }, response, out length);

    private static uint Write(uint status, object value, Span<byte> response, out int length)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (raw.Length > MaximumResponseBytes || raw.Length > response.Length)
        {
            length = 0;
            return InsufficientBuffer;
        }
        raw.CopyTo(response);
        length = raw.Length;
        return status;
    }

    public void Dispose() => admission.Dispose();
}
