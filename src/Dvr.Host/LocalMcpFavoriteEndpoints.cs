using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Dvr.Host;

internal static class LocalMcpFavoriteEndpoints
{
    private const string Root = "/api/local-mcp/v1/control/favorites";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly string[] CursorFields = ["fingerprint", "after"];

    internal static async Task<bool> TryHandleAsync(HttpContext context, DvrStore store, MachineControlActor actor)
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
                throw new FindException(422, "machine-control-target-invalid");
            var list = path == Root;
            var id = list ? null : path[(Root.Length + 1)..];
            if (!list && !LocalMcpControlService.LiteralId(id))
                throw new FindException(422, "machine-control-target-invalid");
            if (request.Method != "GET" && (request.Method != "POST" || list))
                throw new FindException(405, "machine-method-not-allowed");

            object result;
            if (request.Method == "GET")
            {
                Selection selection;
                try { selection = ParseQuery(request, list); }
                catch (Exception error) when (InvalidInput(error))
                { throw new FindException(422, "machine-control-query-invalid"); }
                if (selection.Actor != actor.UserId) throw new FindException(409, "machine-actor-changed");
                result = list ? List(store, actor, selection)
                    : new GuideFavoriteService(store).Get(selection.Actor, id!, actor);
            }
            else
            {
                if (request.QueryString.HasValue)
                    throw new FindException(422, "machine-control-target-invalid");
                Command command;
                try { command = await ReadCommand(request); }
                catch (Exception error) when (InvalidInput(error) || error is IOException or BadHttpRequestException)
                { throw new FindException(422, "machine-control-body-invalid"); }
                if (command.Actor != actor.UserId) throw new FindException(409, "machine-actor-changed");
                context.RequestAborted.ThrowIfCancellationRequested();
                result = new GuideFavoriteService(store).Set(command.Actor, id!, command.Value, command.Version, actor);
            }
            // No reads or cancellation checks follow the setter's committed receipt.
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result, WebJson);
            if (bytes.Length > 114688) throw new FindException(422, "machine-favorite-result-too-large");
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.Body.WriteAsync(bytes.AsMemory(), CancellationToken.None);
            return true;
        }
        catch (FindException error) { return await Reject(context, error.Status, error.Code); }
        catch (LibraryCommandRefusal error) { return await Reject(context, error.Status, error.Code); }
        catch (Exception error) when (error is InvalidOperationException or OverflowException)
        { return await Reject(context, 409, "machine-control-read-unavailable"); }
    }

    private static Page List(DvrStore store, MachineControlActor actor, Selection selection) => store.Db.Read(() =>
    {
        actor.RequireCurrent(store);
        Cursor? cursor;
        try { cursor = selection.Cursor is null ? null : Decode(selection.Cursor); }
        catch (Exception error) when (InvalidInput(error))
        { throw new FindException(422, "machine-control-query-invalid"); }
        var catalogue = new FindService(store).CatalogueVersion();
        var revision = store.Db.Scalar<string>("SELECT CAST(COALESCE(SUM(version),0) AS TEXT) FROM guide_favorites WHERE user_id=?", actor.UserId) ?? "0";
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            actor = actor.UserId, authVersion = actor.AuthVersion, catalogue,
            revision, search = selection.Search, limit = selection.Limit
        })));
        if (cursor is not null && cursor.Fingerprint != fingerprint)
            throw new FindException(409, "machine-control-cursor-stale");
        var after = cursor?.After ?? "";
        var rows = store.Db.Query("""
            WITH favorites AS (
              SELECT g.id AS guide_id,s.name AS source_name,f.version,
                COALESCE((SELECT MIN(c.name) FROM channels c
                  WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
                    AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
                    AND c.last_seen_generation=s.catalog_generation),'Unavailable channel') AS name,
                CASE WHEN s.enabled=1 AND g.generation=s.catalog_generation AND EXISTS (
                  SELECT 1 FROM channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
                    AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
                    AND c.last_seen_generation=s.catalog_generation) THEN 1 ELSE 0 END AS available
              FROM guide_favorites f JOIN source_guides g ON g.id=f.guide_id
              JOIN sources s ON s.id=g.source_id
              WHERE f.user_id=? AND f.is_favorite=1 AND g.id COLLATE BINARY > ?
            )
            SELECT * FROM favorites WHERE ?='' OR INSTR(dvr_fold(name),dvr_fold(?))>0
              OR INSTR(dvr_fold(source_name),dvr_fold(?))>0
            ORDER BY guide_id COLLATE BINARY LIMIT ?
            """, actor.UserId, after, selection.Search, selection.Search, selection.Search, selection.Limit + 1);
        var items = rows.Take(selection.Limit).Select(row => new Item(
            StoredId(row["guide_id"]), Clip((string)row["name"]!), Clip((string)row["source_name"]!),
            true, (long)row["version"]!, (long)row["available"]! == 1)).ToArray();
        var next = rows.Count > selection.Limit
            ? Base64(JsonSerializer.SerializeToUtf8Bytes(new { fingerprint, after = items[^1].GuideId })) : null;
        return new Page(items, next, catalogue);
    });

    private static Selection ParseQuery(HttpRequest request, bool list)
    {
        var raw = request.QueryString.Value;
        if (raw is null || raw.Length is < 2 or > 8192) throw new JsonException();
        var allowed = list ? new[] { "expectedActorUserId", "search", "limit", "cursor" }
            : new[] { "expectedActorUserId" };
        var query = request.Query;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in raw[1..].Split('&'))
        {
            var equals = component.IndexOf('=');
            if (equals < 1) throw new JsonException();
            var name = component[..equals];
            var encoded = component[(equals + 1)..];
            if (!allowed.Contains(name, StringComparer.Ordinal) || !seen.Add(name)
                || !query.TryGetValue(name, out var values) || values.Count != 1 || values[0] is null)
                throw new JsonException();
            var value = values[0]!;
            // The Python transport uses form encoding with uppercase hex escapes.
            if (Form(value) != encoded) throw new JsonException();
        }
        if (seen.Count != query.Count || !seen.Contains("expectedActorUserId")) throw new JsonException();
        var expected = query["expectedActorUserId"][0]!;
        if (!LocalMcpControlService.LiteralId(expected)) throw new JsonException();
        var search = seen.Contains("search") ? query["search"][0]! : "";
        if (search.Length > 120 || search.Any(char.IsControl)) throw new JsonException();
        _ = Utf8.GetByteCount(search);
        var limit = 20;
        if (seen.Contains("limit"))
        {
            var value = query["limit"][0]!;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit is < 1 or > 40 || value != limit.ToString(CultureInfo.InvariantCulture)) throw new JsonException();
        }
        var cursor = seen.Contains("cursor") ? query["cursor"][0] : null;
        if (cursor is not null && (cursor.Length is < 1 or > 4096
            || cursor.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))) throw new JsonException();
        return new Selection(expected, search, limit, cursor);
    }

    private static string Form(string value)
    {
        var output = new StringBuilder();
        foreach (var b in Utf8.GetBytes(value))
        {
            if (b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z'
                or >= (byte)'0' and <= (byte)'9' || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                output.Append((char)b);
            else if (b == 32) output.Append('+');
            else output.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return output.ToString();
    }

    private static async Task<Command> ReadCommand(HttpRequest request)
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
        using var document = Closed(bytes.AsMemory(0, length), ["expectedActorUserId", "isFavorite", "expectedVersion"]);
        var root = document.RootElement;
        var expected = String(root, "expectedActorUserId");
        if (!LocalMcpControlService.LiteralId(expected)) throw new JsonException();
        var flag = root.GetProperty("isFavorite");
        if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException();
        var number = root.GetProperty("expectedVersion");
        var text = number.GetRawText();
        if (number.ValueKind != JsonValueKind.Number || text.Length == 0
            || text.Any(c => c is < '0' or > '9')
            || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var version)) throw new JsonException();
        return new Command(expected, flag.GetBoolean(), version);
    }

    private static JsonDocument Closed(ReadOnlyMemory<byte> bytes, string[] fields)
    {
        _ = Utf8.GetString(bytes.Span);
        var reader = new Utf8JsonReader(bytes.Span, new JsonReaderOptions { MaxDepth = 3 });
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.CurrentDepth != 1 || reader.ValueIsEscaped) throw new JsonException();
                var name = reader.GetString()!;
                if (!fields.Contains(name, StringComparer.Ordinal) || !seen.Add(name)) throw new JsonException();
            }
        if (seen.Count != fields.Length) throw new JsonException();
        var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) { document.Dispose(); throw new JsonException(); }
        return document;
    }

    private static Cursor Decode(string value)
    {
        if (value.Length is < 1 or > 4096 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new JsonException();
        var padded = value.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(padded.PadRight((padded.Length + 3) / 4 * 4, '='));
        if (Base64(bytes) != value) throw new JsonException();
        using var document = Closed(bytes, CursorFields);
        var root = document.RootElement;
        var fingerprint = String(root, "fingerprint");
        var after = String(root, "after");
        if (fingerprint.Length != 64 || fingerprint.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F'))
            || !LocalMcpControlService.LiteralId(after)) throw new JsonException();
        return new Cursor(fingerprint, after);
    }

    private static string String(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        return value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new JsonException();
    }
    private static string Base64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string StoredId(object? value) => value is string id && LocalMcpControlService.LiteralId(id) ? id : throw new InvalidOperationException();
    private static string Clip(string value)
    {
        var output = new StringBuilder(200);
        foreach (var rune in value.EnumerateRunes())
        {
            if (output.Length + rune.Utf16SequenceLength > 200) break;
            output.Append(rune.ToString());
        }
        return output.ToString();
    }
    private static bool InvalidInput(Exception error) => error is JsonException or FormatException or ArgumentException;
    private static bool Owns(string? path) => path is not null && (path.Equals(Root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Root + "/", StringComparison.OrdinalIgnoreCase));
    private static async Task<bool> Reject(HttpContext context, int status, string code)
    {
        await LocalMcpAuthentication.Error(context, status, code);
        return true;
    }
    private sealed record Selection(string Actor, string Search, int Limit, string? Cursor);
    private sealed record Command(string Actor, bool Value, long Version);
    private sealed record Cursor(string Fingerprint, string After);
    private sealed record Item(string GuideId, string Name, string SourceName, bool IsFavorite, long Version, bool Available);
    private sealed record Page(Item[] Items, string? NextCursor, string CatalogueVersion);
}
