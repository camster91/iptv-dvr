using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace Dvr.Host;

internal static class LocalMcpRecordingEndpoints
{
    private const string Prefix = "/api/local-mcp/v1/control";
    private const string ReadinessPath = Prefix + "/recording-readiness";
    private const string IntentsPath = Prefix + "/recording-intents";
    private static readonly string[] SelectionFields = ["airingId", "feedId", "prePaddingSeconds", "postPaddingSeconds", "activateFeed", "acknowledgeUnverifiedCompatibility", "acknowledgeLateStart"];
    private static readonly string[] IntentFields = ["expectedActorUserId", "clientIntentKey", "airingId", "feedId", "expectedCatalogueVersion", "expectedSettingsVersion", "activateFeed", "acknowledgeUnverifiedCompatibility", "acknowledgeLateStart", "prePaddingSeconds", "postPaddingSeconds"];

    internal static async Task<bool> TryHandleAsync(HttpContext context, DvrStore store, MachineControlActor actor)
    {
        var request = context.Request;
        var path = request.Path.Value ?? string.Empty;
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var rawPath = raw?.Split('?', 2)[0];
        if (!Owns(path) && !Owns(rawPath)) return false;

        if (request.PathBase.HasValue || raw is null
            || !string.Equals(raw, path + request.QueryString.Value, StringComparison.Ordinal)
            || !string.Equals(rawPath, path, StringComparison.Ordinal)
            || path.Contains('%')
            || !(path == ReadinessPath || path == IntentsPath || path.StartsWith(IntentsPath + "/", StringComparison.Ordinal)))
            return await Reject(context, 422, "machine-control-target-invalid");

        var review = path == ReadinessPath;
        var collection = path == IntentsPath;
        string? key = null;
        if (!review && !collection)
        {
            key = path[(IntentsPath.Length + 1)..];
            if (!RecordingIntentService.ValidKey(key))
                return await Reject(context, 422, "machine-control-target-invalid");
        }
        if (request.Method != (collection ? "POST" : "GET"))
            return await Reject(context, 405, "machine-method-not-allowed");

        RecordingIntentReply reply;
        if (collection)
        {
            if (request.QueryString.HasValue)
                return await Reject(context, 422, "machine-control-target-invalid");
            if (!string.Equals(request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
                return await Reject(context, 422, "machine-control-body-invalid");

            string expected;
            RecordingIntentRequest intent;
            try
            {
                if (request.ContentLength is > 4096) throw new JsonException();
                var bytes = new byte[4097];
                var length = 0;
                while (length < bytes.Length)
                {
                    var count = await request.Body.ReadAsync(bytes.AsMemory(length), context.RequestAborted);
                    if (count == 0) break;
                    length += count;
                }
                if (length is 0 or > 4096) throw new JsonException();
                using var document = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
                var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in document.RootElement.EnumerateObject())
                    if (!IntentFields.Contains(property.Name, StringComparer.Ordinal)
                        || !fields.TryAdd(property.Name, property.Value)) throw new JsonException();
                if (fields.Count != IntentFields.Length) throw new JsonException();
                expected = Literal(fields["expectedActorUserId"], 256);
                if (!LocalMcpControlService.LiteralId(expected)) throw new JsonException();
                intent = new RecordingIntentRequest(
                    Literal(fields["clientIntentKey"], 36), Literal(fields["airingId"], 128),
                    Literal(fields["feedId"], 128), Literal(fields["expectedCatalogueVersion"], 64),
                    LocalMcpControlService.PositiveInteger(fields["expectedSettingsVersion"]),
                    Boolean(fields["activateFeed"]), Boolean(fields["acknowledgeUnverifiedCompatibility"]),
                    Boolean(fields["acknowledgeLateStart"]), Padding(fields["prePaddingSeconds"]),
                    Padding(fields["postPaddingSeconds"]));
            }
            catch (Exception exception) when (exception is JsonException or IOException or BadHttpRequestException)
            {
                return await Reject(context, 422, "machine-control-body-invalid");
            }
            catch (OperationCanceledException)
            {
                return await WriteReply(context, RecordingIntentService.Problem(409, "recording-intent-cancelled"));
            }
            if (!string.Equals(expected, actor.UserId, StringComparison.Ordinal))
                return await Reject(context, 409, "machine-actor-changed");
            actor.RequireCurrent(store);
            reply = await request.HttpContext.RequestServices.GetRequiredService<RecordingIntentService>()
                .CommitAsync(actor, intent, context.RequestAborted);
        }
        else
        {
            if (!CanonicalQuery(request, review))
                return await Reject(context, 422, "machine-control-query-invalid");
            var query = request.Query;
            if (!query.TryGetValue("expectedActorUserId", out var expected)
                || expected.Count != 1 || !LocalMcpControlService.LiteralId(expected[0]))
                return await Reject(context, 422, "machine-actor-required");
            if (!string.Equals(expected[0], actor.UserId, StringComparison.Ordinal))
                return await Reject(context, 409, "machine-actor-changed");
            actor.RequireCurrent(store);
            if (review)
            {
                RecordingReadinessRequest selection;
                try
                {
                    selection = new RecordingReadinessRequest(query["airingId"][0]!, query["feedId"][0]!,
                        QueryPadding(query["prePaddingSeconds"][0]!), QueryPadding(query["postPaddingSeconds"][0]!),
                        QueryBoolean(query["activateFeed"][0]!), QueryBoolean(query["acknowledgeUnverifiedCompatibility"][0]!),
                        QueryBoolean(query["acknowledgeLateStart"][0]!));
                }
                catch (JsonException)
                {
                    return await Reject(context, 422, "machine-control-query-invalid");
                }
                try
                {
                    var result = request.HttpContext.RequestServices.GetRequiredService<RecordingReadinessService>()
                        .Review(actor, selection, context.RequestAborted);
                    await context.Response.WriteAsJsonAsync(result with { Blockers = result.Blockers.Select(Known).Distinct().ToArray() }, CancellationToken.None);
                    return true;
                }
                catch (RecordingReadinessException exception)
                {
                    return await WriteReply(context, RecordingIntentService.Problem(exception.Status, exception.Code));
                }
            }
            reply = request.HttpContext.RequestServices.GetRequiredService<RecordingIntentService>().Read(actor, key!);
        }
        return await WriteReply(context, reply);
    }

    private static bool Owns(string? path) => path is not null &&
        (path.Equals(ReadinessPath, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(ReadinessPath + "/", StringComparison.OrdinalIgnoreCase)
        || path.Equals(IntentsPath, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(IntentsPath + "/", StringComparison.OrdinalIgnoreCase));

    private static bool CanonicalQuery(HttpRequest request, bool review)
    {
        var query = request.Query;
        var text = request.QueryString.Value;
        if (text is null || text.Length < 2 || text.Length > 4096) return false;
        foreach (var pair in query)
            if (pair.Value.Count != 1 || (pair.Key != "expectedActorUserId"
                && (!review || !SelectionFields.Contains(pair.Key, StringComparer.Ordinal)))) return false;
        if (review && SelectionFields.Any(name => !query.ContainsKey(name))) return false;
        var components = text[1..].Split('&');
        if (components.Length != query.Count) return false;
        foreach (var component in components)
        {
            var equals = component.IndexOf('=');
            if (equals < 1 || !query.TryGetValue(component[..equals], out var value)
                || value.Count != 1 || !string.Equals(component[(equals + 1)..], value[0], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static string Literal(JsonElement element, int maximum)
    {
        if (element.ValueKind != JsonValueKind.String) throw new JsonException();
        var value = element.GetString();
        if (value is not { Length: > 0 } || value.Length > maximum
            || element.GetRawText() != JsonSerializer.Serialize(value)) throw new JsonException();
        return value;
    }

    private static bool Boolean(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new JsonException()
    };

    private static int Padding(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Number) throw new JsonException();
        return QueryPadding(element.GetRawText());
    }

    private static int QueryPadding(string text)
    {
        if (text.Length is 0 or > 4 || text.Any(c => c is < '0' or > '9')
            || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value is < 0 or > 3600 || text != value.ToString(CultureInfo.InvariantCulture)) throw new JsonException();
        return value;
    }

    private static bool QueryBoolean(string text) => text switch
    {
        "true" => true,
        "false" => false,
        _ => throw new JsonException()
    };

    // MCP clients only accept the reasons they were built with and call any other answer "response-invalid", which looks
    // as if the booking failed. A newer reason goes out as the nearest one they know; the web pages still get the exact one.
    internal static string Known(string code) => code switch
    {
        BookingLimits.AlreadyBooked or BookingLimits.TooManyCourt => BookingLimits.TooMany,
        "provider-guide-station-mismatch" => "recording-selection-not-found",
        "capture-spool-invalid" => "storage-root-unverifiable",
        _ => code
    };

    internal static string KnownPayload(string payload)
    {
        if (JsonNode.Parse(payload) is not JsonObject reply || (string?)reply["code"] is not { } code || Known(code) == code) return payload;
        reply["code"] = Known(code);
        reply["title"] = Known(code);
        return reply.ToJsonString();
    }

    private static async Task<bool> WriteReply(HttpContext context, RecordingIntentReply reply)
    {
        context.Response.StatusCode = reply.Status;
        context.Response.ContentType = reply.Status >= 400 ? "application/problem+json" : "application/json";
        await context.Response.WriteAsync(KnownPayload(reply.Payload), CancellationToken.None);
        return true;
    }

    private static async Task<bool> Reject(HttpContext context, int status, string code)
    {
        await LocalMcpAuthentication.Error(context, status, code);
        return true;
    }
}
