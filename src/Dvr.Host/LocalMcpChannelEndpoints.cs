using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Dvr.Host;

internal static class LocalMcpChannelEndpoints
{
    private const string PathRoot = "/api/local-mcp/v1/control/channels";
    private const int MaximumPageBytes = 81920;
    private static readonly JsonSerializerOptions PageJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] QueryNames = ["expectedActorUserId", "sourceId", "search", "limit", "cursor"];
    private static readonly string[] BodyNames = ["expectedActorUserId", "expectedFeedVersion", "expectedSourceId", "expectedSourceVersion", "enabled", "guideAction", "guideKey"];
    private static readonly string[] CursorNames = ["actor", "authVersion", "source", "sourceVersion", "search", "fingerprint", "after"];

    internal static async Task<bool> TryHandleAsync(HttpContext context, DvrStore store, MachineControlActor actor)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "";
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var rawPath = raw?.Split('?', 2)[0];
        if (!Owns(path) && !Owns(rawPath)) return false;
        if (request.PathBase.HasValue || raw is null || rawPath != path
            || raw != path + request.QueryString.Value || path.Contains('%')
            || !(path == PathRoot || path.StartsWith(PathRoot + "/", StringComparison.Ordinal)))
            return await Reject(context, 422, "machine-control-target-invalid");
        try
        {
            if (path == PathRoot)
            {
                if (request.Method != "GET") return await Reject(context, 405, "machine-method-not-allowed");
                byte[] page;
                try
                {
                    var selection = ParseQuery(request);
                    if (selection.Actor != actor.UserId) return await Reject(context, 409, "machine-actor-changed");
                    var cursor = selection.Cursor is null ? null : DecodeCursor(selection.Cursor);
                    // Binding precedes source existence checks, including unknown sources.
                    if (cursor is not null && (cursor.Actor != actor.UserId || cursor.AuthVersion != actor.AuthVersion
                        || cursor.Source != selection.Source || cursor.Search != selection.Search))
                        throw new LibraryCommandRefusal(409, "machine-control-cursor-stale");
                    page = store.Db.Transaction<byte[]>(() =>
                    {
                        actor.RequireCurrent(store);
                        var source = store.Db.Query("SELECT version,catalog_generation FROM sources WHERE id=? COLLATE BINARY", selection.Source).SingleOrDefault();
                        if (source is null) throw new LibraryCommandRefusal(cursor is null ? 404 : 409,
                            cursor is null ? "source-not-found" : "machine-control-cursor-stale");
                        var sourceVersion = (long)source["version"]!;
                        var aggregate = store.Db.Query("SELECT COUNT(*) AS n,COALESCE(SUM(version),0) AS v FROM channels WHERE source_id=? COLLATE BINARY", selection.Source).Single();
                        var fingerprint = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(
                            string.Join(":", sourceVersion.ToString(CultureInfo.InvariantCulture),
                                Convert.ToString(source["catalog_generation"], CultureInfo.InvariantCulture),
                                Convert.ToString(aggregate["n"], CultureInfo.InvariantCulture),
                                Convert.ToString(aggregate["v"], CultureInfo.InvariantCulture)))));
                        if (cursor is not null && (cursor.SourceVersion != sourceVersion || cursor.Fingerprint != fingerprint))
                            throw new LibraryCommandRefusal(409, "machine-control-cursor-stale");
                        var after = cursor?.After;
                        // SQL bounds materialized rows; registered dvr_fold supplies invariant Unicode search folding.
                        // Do not materialize arbitrarily large legacy guide fields, even in lookahead.
                        // The flag is private: omitted fields never reach an exported item.
                        var rows = store.Db.Query("SELECT id,name,CASE WHEN length(CAST(guide_key AS BLOB))>? THEN NULL ELSE guide_key END AS guide_key,CASE WHEN length(CAST(suggested_guide_key AS BLOB))>? THEN NULL ELSE suggested_guide_key END AS suggested_guide_key,CASE WHEN length(CAST(guide_key AS BLOB))>? OR length(CAST(suggested_guide_key AS BLOB))>? THEN 1 ELSE 0 END AS guide_too_large,guide_override_state,enabled,version FROM channels WHERE source_id=? COLLATE BINARY AND catalog_state='active' AND (? IS NULL OR id COLLATE BINARY > ?) AND (?='' OR INSTR(dvr_fold(name),dvr_fold(?))>0) ORDER BY id COLLATE BINARY LIMIT ?",
                            MaximumPageBytes, MaximumPageBytes, MaximumPageBytes, MaximumPageBytes,
                            selection.Source, after, after, selection.Search, selection.Search, selection.Limit + 1);
                        var items = new List<Item>(selection.Limit);
                        byte[]? boundedPage = null;
                        foreach (var r in rows.Take(selection.Limit))
                        {
                            if ((long)r["guide_too_large"]! == 1)
                            {
                                if (boundedPage is not null) return boundedPage;
                                throw new LibraryCommandRefusal(422, "machine-channel-item-too-large");
                            }
                            var item = new Item(
                                StoredId(r["id"]), Clip((string)r["name"]!), r["guide_key"] as string,
                                r["suggested_guide_key"] as string, (string)r["guide_override_state"]!,
                                (long)r["enabled"]! == 1, (long)r["version"]!);
                            items.Add(item);
                            // Reserve the actual cursor envelope whenever any fetched row remains.
                            // A previously accepted page already points at its last emitted item.
                            var next = rows.Count > items.Count ? EncodeCursor(new Cursor(actor.UserId,
                                actor.AuthVersion, selection.Source, sourceVersion, selection.Search, fingerprint, item.Id)) : null;
                            var candidate = EncodePage(new Page(selection.Source, sourceVersion, items.ToArray(), next));
                            if (candidate is null)
                            {
                                if (boundedPage is not null) return boundedPage;
                                throw new LibraryCommandRefusal(422, "machine-channel-item-too-large");
                            }
                            boundedPage = candidate;
                        }
                        return boundedPage ?? EncodePage(new Page(selection.Source, sourceVersion, [], null))
                            ?? throw new LibraryCommandRefusal(422, "machine-channel-item-too-large");
                    });
                }
                catch (Exception error) when (error is JsonException or FormatException or DecoderFallbackException or EncoderFallbackException or ArgumentException)
                { return await Reject(context, 422, "machine-control-query-invalid"); }
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.Body.WriteAsync(page.AsMemory(), CancellationToken.None);
                return true;
            }
            var id = path[(PathRoot.Length + 1)..];
            if (!LocalMcpControlService.LiteralId(id) || request.QueryString.HasValue)
                return await Reject(context, 422, "machine-control-target-invalid");
            if (request.Method != "POST") return await Reject(context, 405, "machine-method-not-allowed");
            Command command;
            try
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
                using var document = ClosedObject(bytes.AsMemory(0, length), BodyNames);
                var root = document.RootElement;
                var action = String(root, "guideAction");
                var guideElement = root.GetProperty("guideKey");
                string? guide = guideElement.ValueKind == JsonValueKind.Null ? null : String(root, "guideKey");
                if (action is not ("preserve" or "set" or "clear")
                    || (action == "set" ? !ValidText(guide, 4096, false) : guide is not null)) throw new JsonException();
                var flag = root.GetProperty("enabled");
                if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException();
                command = new Command(Id(root, "expectedActorUserId"),
                    LocalMcpControlService.PositiveInteger(root.GetProperty("expectedFeedVersion")),
                    Id(root, "expectedSourceId"), LocalMcpControlService.PositiveInteger(root.GetProperty("expectedSourceVersion")),
                    flag.GetBoolean(), action, guide);
            }
            catch (Exception error) when (error is JsonException or IOException or BadHttpRequestException or ArgumentException)
            { return await Reject(context, 422, "machine-control-body-invalid"); }
            if (command.Actor != actor.UserId) return await Reject(context, 409, "machine-actor-changed");
            var reply = await new ChannelCommands(store).UpdateAsync(actor, id, command.FeedVersion,
                command.Source, command.SourceVersion, command.Enabled, command.Action, command.Guide, request.HttpContext.RequestAborted);
            await context.Response.WriteAsJsonAsync(reply.Receipt, CancellationToken.None);
            return true;
        }
        catch (LibraryCommandRefusal refusal) { return await Reject(context, refusal.Status, refusal.Code); }
        catch (LibraryCommandOutcomeUnknown) { return await Reject(context, 503, "machine-command-outcome-unknown"); }
        catch (Exception error) when (error is InvalidOperationException or IOException or OperationCanceledException or OverflowException)
        { return await Reject(context, 503, "machine-command-outcome-unknown"); }
    }

    private static byte[]? EncodePage(Page page)
    {
        using var output = new PageBuffer();
        try
        {
            JsonSerializer.Serialize(output, page, PageJsonOptions);
            return output.ToArray();
        }
        catch (PageBudgetExceededException) { return null; }
    }

    private sealed class PageBudgetExceededException : Exception { }

    private sealed class PageBuffer : MemoryStream
    {
        internal PageBuffer() : base(MaximumPageBytes) { }

        private void Check(int count)
        {
            if (count < 0 || Position > MaximumPageBytes - count)
                throw new PageBudgetExceededException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }
    }

    private static Selection ParseQuery(HttpRequest request)
    {
        var raw = request.QueryString.Value;
        if (raw is null || raw.Length < 2 || raw.Length > 32768) throw new JsonException();
        var query = request.Query;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in raw[1..].Split('&'))
        {
            var equals = component.IndexOf('=');
            if (equals < 1) throw new JsonException();
            var name = component[..equals];
            if (!QueryNames.Contains(name, StringComparer.Ordinal) || !seen.Add(name)
                || !query.TryGetValue(name, out var values) || values.Count != 1) throw new JsonException();
            var decoded = DecodeQueryValue(component[(equals + 1)..]);
            if (decoded != values[0]) throw new JsonException();
        }
        if (seen.Count != query.Count || !seen.Contains("expectedActorUserId") || !seen.Contains("sourceId")) throw new JsonException();
        var actor = query["expectedActorUserId"][0]!;
        var source = query["sourceId"][0]!;
        if (!LocalMcpControlService.LiteralId(actor) || !LocalMcpControlService.LiteralId(source)) throw new JsonException();
        var search = seen.Contains("search") ? query["search"][0]! : "";
        if (search.Length > 120 || !ValidText(search, 480, true)) throw new JsonException();
        var limit = 20;
        if (seen.Contains("limit"))
        {
            var text = query["limit"][0]!;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit is < 1 or > 40 || text != limit.ToString(CultureInfo.InvariantCulture)) throw new JsonException();
        }
        var cursor = seen.Contains("cursor") ? query["cursor"][0] : null;
        if (cursor is not null && (cursor.Length is 0 or > 4096)) throw new JsonException();
        return new Selection(actor, source, search, limit, cursor);
    }

    private static string DecodeQueryValue(string value)
    {
        using var output = new MemoryStream();
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '%')
            {
                if (i + 2 >= value.Length || !byte.TryParse(value.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)) throw new JsonException();
                output.WriteByte(b); i += 2;
            }
            else
            {
                if (c > 127) throw new JsonException();
                output.WriteByte(c == '+' ? (byte)' ' : (byte)c);
            }
        }
        return Utf8.GetString(output.ToArray());
    }

    private static JsonDocument ClosedObject(ReadOnlyMemory<byte> bytes, string[] names)
    {
        _ = Utf8.GetString(bytes.Span);
        var reader = new Utf8JsonReader(bytes.Span, new JsonReaderOptions { MaxDepth = 3 });
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.CurrentDepth != 1 || reader.ValueIsEscaped) throw new JsonException();
                var name = reader.GetString()!;
                if (!names.Contains(name, StringComparer.Ordinal) || !seen.Add(name)) throw new JsonException();
            }
        if (seen.Count != names.Length) throw new JsonException();
        var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) { document.Dispose(); throw new JsonException(); }
        return document;
    }

    private static Cursor DecodeCursor(string value)
    {
        if (value.Any(c => !(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))) throw new JsonException();
        var text = value.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='));
        if (bytes.Length > 3072 || Base64(bytes) != value) throw new JsonException();
        using var document = ClosedObject(bytes, CursorNames);
        var root = document.RootElement;
        var search = String(root, "search");
        var hash = String(root, "fingerprint");
        if (search.Length > 120 || !ValidText(search, 480, true)
            || hash.Length != 64 || hash.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F'))) throw new JsonException();
        return new Cursor(Id(root, "actor"), LocalMcpControlService.PositiveInteger(root.GetProperty("authVersion")),
            Id(root, "source"), LocalMcpControlService.PositiveInteger(root.GetProperty("sourceVersion")),
            search, hash, Id(root, "after"));
    }
    private static string EncodeCursor(Cursor cursor) => Base64(JsonSerializer.SerializeToUtf8Bytes(new
    {
        actor = cursor.Actor, authVersion = cursor.AuthVersion, source = cursor.Source,
        sourceVersion = cursor.SourceVersion, search = cursor.Search, fingerprint = cursor.Fingerprint, after = cursor.After
    }));
    private static string Base64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string String(JsonElement root, string name)
    {
        var element = root.GetProperty(name);
        if (element.ValueKind != JsonValueKind.String) throw new JsonException();
        return element.GetString() ?? throw new JsonException();
    }
    private static string Id(JsonElement root, string name)
    {
        var id = String(root, name);
        if (!LocalMcpControlService.LiteralId(id)) throw new JsonException();
        return id;
    }
    private static string StoredId(object? value) => value is string id && LocalMcpControlService.LiteralId(id) ? id : throw new InvalidOperationException();
    private static bool ValidText(string? value, int maximumBytes, bool allowEmpty)
    {
        if (value is null || (!allowEmpty && value.Length == 0) || value.Any(char.IsControl)) return false;
        try { return Utf8.GetByteCount(value) <= maximumBytes; }
        catch (EncoderFallbackException) { return false; }
    }
    private static string Clip(string value)
    {
        var bytes = Utf8.GetBytes(value);
        if (bytes.Length <= 4096) return value;
        var length = 4096;
        while (length > 0 && (bytes[length] & 0xC0) == 0x80) length--;
        return Utf8.GetString(bytes, 0, length);
    }
    private static bool Owns(string? path) => path is not null && (path.Equals(PathRoot, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(PathRoot + "/", StringComparison.OrdinalIgnoreCase));
    private static async Task<bool> Reject(HttpContext context, int status, string code)
    {
        await LocalMcpAuthentication.Error(context, status, code);
        return true;
    }
    private sealed record Selection(string Actor, string Source, string Search, int Limit, string? Cursor);
    private sealed record Cursor(string Actor, long AuthVersion, string Source, long SourceVersion, string Search, string Fingerprint, string After);
    private sealed record Command(string Actor, long FeedVersion, string Source, long SourceVersion, bool Enabled, string Action, string? Guide);
    private sealed record Item(string Id, string Name, string? GuideKey, string? SuggestedGuideKey, string GuideOverrideState, bool Enabled, long Version);
    private sealed record Page(string SourceId, long SourceVersion, Item[] Items, string? NextCursor);
}
