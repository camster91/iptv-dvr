using System.Text.Json;

namespace Dvr.Host;

internal static class RecordingIntentEndpoints
{
    private static readonly string[] Fields = ["clientIntentKey", "airingId", "feedId",
        "expectedCatalogueVersion", "expectedSettingsVersion", "activateFeed",
        "acknowledgeUnverifiedCompatibility", "acknowledgeLateStart",
        "prePaddingSeconds", "postPaddingSeconds"];

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/recording-intents/{clientIntentKey}",
            (string clientIntentKey, HttpContext ctx, RecordingIntentService service) =>
            {
                if (ctx.Items[typeof(SessionAuth)] is not SessionAuth actor)
                    return Result(RecordingIntentService.Problem(401, "authentication-required"));
                if (!ExpectedActorMatches(ctx.Request, actor))
                    return Result(RecordingIntentService.Problem(409, "recording-actor-changed"));
                return Result(service.Read(actor.UserId, clientIntentKey));
            });
        api.MapPost("/recording-intents", async (HttpContext ctx, RecordingIntentService service, CancellationToken ct) =>
        {
            if (ctx.Items[typeof(SessionAuth)] is not SessionAuth actor)
                return Result(RecordingIntentService.Problem(401, "authentication-required"));
            if (!ExpectedActorMatches(ctx.Request, actor))
                return Result(RecordingIntentService.Problem(409, "recording-actor-changed"));
            try
            {
                using var document = await JsonDocument.ParseAsync(ctx.Request.Body,
                    new JsonDocumentOptions { MaxDepth = 4 }, ct);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in root.EnumerateObject())
                    if (!Fields.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                        throw new JsonException();
                if (seen.Count != Fields.Length) throw new JsonException();
                var request = new RecordingIntentRequest(
                    Literal(root, "clientIntentKey", 36), Literal(root, "airingId", 128),
                    Literal(root, "feedId", 128), Literal(root, "expectedCatalogueVersion", 64),
                    Integer(root, "expectedSettingsVersion"), Boolean(root, "activateFeed"),
                    Boolean(root, "acknowledgeUnverifiedCompatibility"), Boolean(root, "acknowledgeLateStart"),
                    checked((int)Integer(root, "prePaddingSeconds")), checked((int)Integer(root, "postPaddingSeconds")));
                return Result(await service.CommitAsync(actor.UserId, request, ct));
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or OverflowException)
            { return Result(RecordingIntentService.Problem(422, "recording-intent-invalid")); }
            catch (OperationCanceledException)
            { return Result(RecordingIntentService.Problem(409, "recording-intent-cancelled")); }
        });
    }

    private static bool ExpectedActorMatches(HttpRequest request, SessionAuth actor) =>
        !request.Headers.TryGetValue("X-DVR-Expected-User", out var expected)
        || expected.Count == 1 && string.Equals(expected[0], actor.UserId, StringComparison.Ordinal);

    private static string Literal(JsonElement root, string field, int maximum)
    {
        var element = root.GetProperty(field);
        if (element.ValueKind != JsonValueKind.String) throw new JsonException();
        var value = element.GetString();
        if (value is not { Length: > 0 } || value.Length > maximum
            || element.GetRawText() != JsonSerializer.Serialize(value)) throw new JsonException();
        return value;
    }

    private static long Integer(JsonElement root, string field)
    {
        var element = root.GetProperty(field);
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var value)) throw new JsonException();
        return value;
    }

    private static bool Boolean(JsonElement root, string field) => root.GetProperty(field).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new JsonException()
    };

    private static IResult Result(RecordingIntentReply reply) => Results.Text(reply.Payload,
        reply.Status >= 400 ? "application/problem+json" : "application/json", statusCode: reply.Status);
}
