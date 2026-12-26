using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Dvr.Host;

internal static class LocalMcpPlaybackEndpoints
{
    private const string Root = "/api/local-mcp/v1/control/playback-leases";

    internal static async Task<bool> TryHandleAsync(HttpContext context, MachineControlActor actor)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "";
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var rawPath = raw?.Split('?', 2)[0];
        if (!Owns(path) && !Owns(rawPath)) return false;
        try
        {
            if (request.PathBase.HasValue || raw is null || rawPath != path
                || raw != path + request.QueryString.Value || path.Contains('%')
                || !(path == Root || path.StartsWith(Root + "/", StringComparison.Ordinal)))
                throw new LibraryCommandRefusal(422, "machine-control-target-invalid");
            var create = path == Root;
            string? id = null;
            string? action = null;
            if (!create)
            {
                var parts = path[(Root.Length + 1)..].Split('/');
                if (parts.Length is < 1 or > 2 || !Literal(parts[0], 128)
                    || (parts.Length == 2 && parts[1] is not ("renew" or "release")))
                    throw new LibraryCommandRefusal(422, "machine-control-target-invalid");
                id = parts[0];
                action = parts.Length == 2 ? parts[1] : null;
            }
            var read = !create && action is null;
            if (request.Method != (read ? "GET" : "POST"))
                throw new LibraryCommandRefusal(405, "machine-method-not-allowed");

            string expected;
            string owner;
            string? recording = null;
            if (read)
            {
                try
                {
                    (expected, owner) = Query(request);
                    if (request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
                        throw new JsonException();
                }
                catch (Exception error) when (error is JsonException or ArgumentException or BadHttpRequestException)
                { throw new LibraryCommandRefusal(422, "machine-control-query-invalid"); }
            }
            else
            {
                if (request.QueryString.HasValue)
                    throw new LibraryCommandRefusal(422, "machine-control-target-invalid");
                try { (expected, owner, recording) = await Command(request, create); }
                catch (Exception error) when (error is JsonException or ArgumentException or IOException or BadHttpRequestException)
                { throw new LibraryCommandRefusal(422, "machine-control-body-invalid"); }
            }

            // Cancellation is checked before entering the transaction only.
            context.RequestAborted.ThrowIfCancellationRequested();
            var service = context.RequestServices.GetRequiredService<PlaybackLeaseService>();
            var receipt = create ? service.Create(actor, expected, owner, recording!)
                : read ? service.Read(actor, expected, owner, id!)
                : action == "renew" ? service.Renew(actor, expected, owner, id!)
                : service.Release(actor, expected, owner, id!);
            context.Response.StatusCode = create ? 201 : 200;
            await context.Response.WriteAsJsonAsync(receipt, CancellationToken.None);
            return true;
        }
        catch (LibraryCommandRefusal error) { return await Reject(context, error.Status, error.Code); }
        catch (LibraryCommandOutcomeUnknown) { return await Reject(context, 503, "machine-command-outcome-unknown"); }
    }

    private static (string Actor, string Owner) Query(HttpRequest request)
    {
        var raw = request.QueryString.Value;
        if (raw is null || raw.Length is < 2 or > 512) throw new JsonException();
        var components = raw[1..].Split('&');
        if (components.Length != 2 || request.Query.Count != 2) throw new JsonException();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var component in components)
        {
            var equals = component.IndexOf('=');
            if (equals < 1) throw new JsonException();
            var name = component[..equals];
            var value = component[(equals + 1)..];
            if (name is not ("expectedActorUserId" or "ownerId")
                || !fields.TryAdd(name, value)
                || !request.Query.TryGetValue(name, out var parsed) || parsed.Count != 1
                || !string.Equals(parsed[0], value, StringComparison.Ordinal)) throw new JsonException();
        }
        if (!fields.TryGetValue("expectedActorUserId", out var actor)
            || !fields.TryGetValue("ownerId", out var owner)
            || !Literal(actor, 256) || !Literal(owner, 128)) throw new JsonException();
        return (actor, owner);
    }

    private static async Task<(string Actor, string Owner, string? Recording)> Command(HttpRequest request, bool create)
    {
        if (!string.Equals(request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase)
            || request.ContentLength is > 4096) throw new JsonException();
        var bytes = new byte[4097];
        var length = 0;
        while (length < bytes.Length)
        {
            var count = await request.Body.ReadAsync(bytes.AsMemory(length), request.HttpContext.RequestAborted);
            if (count == 0) break;
            length += count;
        }
        if (length is 0 or > 4096) throw new JsonException();
        return Parse(bytes.AsMemory(0, length), create);
    }

    private static (string Actor, string Owner, string? Recording) Parse(ReadOnlyMemory<byte> bytes, bool create)
    {
        var names = create ? new[] { "expectedActorUserId", "ownerId", "recordingId" }
            : new[] { "expectedActorUserId", "ownerId" };
        var reader = new Utf8JsonReader(bytes.Span, new JsonReaderOptions { MaxDepth = 4 });
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.PropertyName
                && (reader.CurrentDepth != 1 || reader.ValueIsEscaped
                    || !names.Contains(reader.GetString(), StringComparer.Ordinal)
                    || !seen.Add(reader.GetString()!))) throw new JsonException();
        if (seen.Count != names.Length) throw new JsonException();
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        string Field(string name, int maximum)
        {
            var field = root.GetProperty(name);
            if (field.ValueKind != JsonValueKind.String || !Literal(field.GetString(), maximum)) throw new JsonException();
            return field.GetString()!;
        }
        return (Field("expectedActorUserId", 256), Field("ownerId", 128), create ? Field("recordingId", 128) : null);
    }

    private static bool Literal(string? value, int maximum) => value is { Length: > 0 }
        && value.Length <= maximum
        && value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '~' or '-');
    private static bool Owns(string? path) => path is not null
        && (path.Equals(Root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Root + "/", StringComparison.OrdinalIgnoreCase));
    private static async Task<bool> Reject(HttpContext context, int status, string code)
    {
        await LocalMcpAuthentication.Error(context, status, code);
        return true;
    }
}
