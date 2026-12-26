using System.Globalization;

namespace Dvr.Host;

internal static class CoreRecordingEndpoints
{
    internal static void Map(RouteGroupBuilder api)
    {
        RecordingIntentEndpoints.Map(api);
        api.MapGet("/recording-readiness", (HttpRequest request, RecordingReadinessService service, CancellationToken ct) =>
        {
            try
            {
                var selection = Parse(request.Query);
                return Results.Ok(service.Review(selection, ct));
            }
            catch (RecordingReadinessException exception)
            {
                return Results.Json(
                    new RecordingReadinessProblem("about:blank", exception.Code, exception.Code, exception.Status),
                    statusCode: exception.Status, contentType: "application/problem+json");
            }
        });
    }

    private static RecordingReadinessRequest Parse(IQueryCollection query) => new(
        Id(query, "airingId"), Id(query, "feedId"),
        Padding(query, "prePaddingSeconds", 60), Padding(query, "postPaddingSeconds", 120),
        Boolean(query, "activateFeed"), Boolean(query, "acknowledgeUnverifiedCompatibility"),
        Boolean(query, "acknowledgeLateStart"));

    private static string? Optional(IQueryCollection query, string key, int maximumLength)
    {
        if (!query.TryGetValue(key, out var values)) return null;
        if (values.Count != 1 || values[0] is not string text || text.Length > maximumLength)
            throw new RecordingReadinessException(RecordingReadinessError.QueryInvalid);
        return text;
    }

    private static string Id(IQueryCollection query, string key)
    {
        var value = Optional(query, key, 128);
        if (value is not { Length: > 0 } || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new RecordingReadinessException(RecordingReadinessError.QueryInvalid);
        return value;
    }

    private static int Padding(IQueryCollection query, string key, int fallback)
    {
        var raw = Optional(query, key, 10);
        if (raw is null) return fallback;
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 0 or > 3600)
            throw new RecordingReadinessException(RecordingReadinessError.PaddingInvalid);
        return value;
    }

    private static bool Boolean(IQueryCollection query, string key)
    {
        var raw = Optional(query, key, 5);
        if (raw is null) return false;
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
        throw new RecordingReadinessException(RecordingReadinessError.QueryInvalid);
    }
}
