using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Dvr.Host;

internal sealed class LocalMcpAuthentication(LocalMcpCredential credential, string listenUrl)
{
    internal const string Prefix = "/api/local-mcp";
    private const int MaximumBody = 4096;
    private readonly object nonceGate = new();
    private readonly Dictionary<string, long> nonces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, long>> apiNonces = new(StringComparer.Ordinal);
    private readonly Uri listener = new(listenUrl, UriKind.Absolute);

    internal async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.Path.StartsWithSegments(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        var activity = context.RequestServices.GetRequiredService<DvrStore>().Activity;
        IDisposable? intake = null;
        // Only the server's body detection feature can establish bodylessness.
        // Bodyful legitimate clients share the bounded anonymous intake pool.
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? true)
        {
            intake = activity.TryEnterIntake(out var refusal);
            if (intake is null)
            {
                await Error(context, refusal!.Status, refusal.Code);
                await context.Response.CompleteAsync();
                return;
            }
        }
        using (intake)
        {
            await InvokeMachineAsync(context, activity, intake);
            await context.Response.CompleteAsync();
        }
    }

    private async Task InvokeMachineAsync(HttpContext context, ActivityAdmission activity, IDisposable? intake)
    {
        if (!credential.Enabled) { await Error(context, 404, "machine-disabled"); return; }
        if (!Boundary(context)) { await Error(context, 401, "machine-authentication-required"); return; }
        var request = context.Request;
        var apiMode = request.Headers.ContainsKey("X-DVR-API-Credential");
        ApiCredentialLease? loaded = null;
        if (apiMode)
        {
            if (!Single(request.Headers["X-DVR-API-Credential"], out var id)
                || !ApiCredentialEndpoints.CanonicalId(id)
                || request.Headers.Keys.Any(name => name.StartsWith("X-DVR-MCP-", StringComparison.OrdinalIgnoreCase)))
            { await Error(context, 401, "api-credential-authentication-required"); return; }
            try { loaded = context.RequestServices.GetRequiredService<ApiCredentialStore>().Load(id); }
            catch { await Error(context, 503, "api-credential-key-unavailable"); return; }
            if (loaded is null)
            { await Error(context, 401, "api-credential-authentication-required"); return; }
        }
        else if (request.Headers.Keys.Any(name => name.StartsWith("X-DVR-API-", StringComparison.OrdinalIgnoreCase)))
        { await Error(context, 401, "api-credential-authentication-required"); return; }
        using var apiAuthority = loaded;
        if (apiAuthority is null && !credential.Available)
        { await Error(context, 503, "machine-key-unavailable"); return; }
        var headerPrefix = apiMode ? "X-DVR-API-" : "X-DVR-MCP-";
        string time = "", nonce = "", signature = "";
        MemoryStream? bufferedBody = null;
        var originalBody = request.Body;
        try
        {
            if (!Single(request.Headers[headerPrefix + "Time"], out time) ||
                !Single(request.Headers[headerPrefix + "Nonce"], out nonce) ||
                !Single(request.Headers[headerPrefix + "Signature"], out signature) ||
                time.Length is < 1 or > 16 || !LowerHex(nonce, 32) || !LowerHex(signature, 64) ||
                !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) ||
                milliseconds.ToString(CultureInfo.InvariantCulture) != time ||
                Math.Abs((decimal)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - milliseconds) > 30000)
            { await Error(context, 401, "machine-authentication-required"); return; }

            var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (target is null || target.Length > 8192 || !target.StartsWith('/'))
            { await Error(context, 401, "machine-authentication-required"); return; }
            if (request.ContentLength > MaximumBody)
            { await Error(context, 401, "machine-authentication-required"); return; }

            // A fixed-size read bounds both chunked and length-delimited requests.
            // Reset to position zero for future JSON handlers after verification.
            var raw = new byte[MaximumBody + 1];
            var used = 0;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                while (used < raw.Length)
                {
                    var read = await originalBody.ReadAsync(raw.AsMemory(used), deadline.Token);
                    if (read == 0) break;
                    used += read;
                }
            }
            if (used > MaximumBody || (request.Method == "GET" && used != 0))
            { await Error(context, 401, "machine-authentication-required"); return; }
            var expected = Mac(apiAuthority, "dvr-mcp-v1", "request", request.Method.ToUpperInvariant(),
                target, time, nonce, Hex(SHA256.HashData(raw.AsSpan(0, used))));
            if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(signature)))
            { await Error(context, 401, "machine-authentication-required"); return; }
            // Authenticate revocation refusals without spending another client's
            // replay budget. Dispatch rechecks durable state before any read.
            var refused = apiAuthority is not null && context.RequestServices
                .GetRequiredService<ApiCredentialStore>().CurrentRefusal(apiAuthority) is not null;
            if (!refused && !Consume(nonce, apiAuthority?.Id))
            { await Error(context, 401, "machine-authentication-required"); return; }
            bufferedBody = new MemoryStream(raw, 0, used, writable: false);
            request.Body = bufferedBody;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            request.Body = originalBody;
            bufferedBody?.Dispose();
            context.Abort();
            return;
        }
        catch
        {
            request.Body = originalBody;
            bufferedBody?.Dispose();
            await Error(context, 401, "machine-authentication-required");
            return;
        }

        try
        {
            // Classify only the exact canonical path; the complete raw target,
            // including its query, was authenticated unchanged above.
            var target = request.Path.Value;
            var control = request.Method == "GET" &&
                (target == "/api/local-mcp/v1/control/health" ||
                 target == "/api/local-mcp/v1/control/capabilities");
            ActivityRefusal? refusal = null;
            using var admission = control ? null : activity.TryEnter(out refusal);
            if (!control && admission is null)
            {
                // Gate refusals precede signed response handling.
                await Error(context, refusal!.Status, refusal.Code);
                await context.Response.CompleteAsync();
                return;
            }
            // Acquire work before releasing intake: draining never sees a gap.
            // The outer owner also disposes intake on every authentication exit.
            intake?.Dispose();
            await AuthenticatedResponse(context, time, nonce, apiAuthority);
            await context.Response.CompleteAsync();
        }
        finally
        {
            request.Body = originalBody;
            bufferedBody?.Dispose();
        }
    }

    private bool Boundary(HttpContext context)
    {
        var request = context.Request;
        if (listener.Scheme != "http" || listener.Host != "127.0.0.1" ||
            listener.UserInfo.Length != 0 || listener.AbsolutePath != "/" ||
            listener.Query.Length != 0 || listener.Fragment.Length != 0 ||
            request.Scheme != "http" || request.PathBase.HasValue ||
            !IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) ||
            !IPAddress.Loopback.Equals(context.Connection.LocalIpAddress) ||
            context.Connection.LocalPort != listener.Port ||
            !Single(request.Headers.Host, out var host) ||
            host != "127.0.0.1:" + listener.Port.ToString(CultureInfo.InvariantCulture) ||
            request.Headers.ContainsKey("Authorization")) return false;
        foreach (var header in request.Headers.Keys)
            if (header.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                header.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) return false;
        // Inspect raw cookie fields as well as parsed cookies, including empty values.
        foreach (var value in request.Headers.Cookie)
            foreach (var part in (value ?? "").Split(';'))
            {
                var separator = part.IndexOf('=');
                var name = (separator < 0 ? part : part[..separator]).Trim();
                if (name.Equals("dvr_session", StringComparison.OrdinalIgnoreCase)) return false;
            }
        return !request.Cookies.ContainsKey("dvr_session");
    }

    private bool Consume(string nonce, string? credentialId)
    {
        lock (nonceGate)
        {
            var now = Environment.TickCount64;
            var bucket = nonces;
            if (credentialId is not null)
            {
                foreach (var id in apiNonces.Keys.ToArray())
                {
                    var entries = apiNonces[id];
                    foreach (var expired in entries.Where(pair => now - pair.Value >= 60000).Select(pair => pair.Key).ToArray())
                        entries.Remove(expired);
                    if (entries.Count == 0) apiNonces.Remove(id);
                }
                if (!apiNonces.TryGetValue(credentialId, out bucket))
                {
                    if (apiNonces.Count >= 32) return false;
                    bucket = new Dictionary<string, long>(StringComparer.Ordinal);
                    apiNonces.Add(credentialId, bucket);
                }
            }
            foreach (var expired in bucket.Where(pair => now - pair.Value >= 60000).Select(pair => pair.Key).ToArray())
                bucket.Remove(expired);
            // Independent bounded buckets reserve legacy admission and isolate clients.
            if (bucket.Count >= (credentialId is null ? 2048 : 128) || bucket.ContainsKey(nonce)) return false;
            bucket.Add(nonce, now);
            return true;
        }
    }

    private byte[] Mac(ApiCredentialLease? authority, params string[] fields) =>
        authority is null ? credential.Mac(fields) : authority.Mac(fields);

    private async Task AuthenticatedResponse(HttpContext context, string time, string nonce, ApiCredentialLease? apiAuthority)
    {
        var original = context.Features.Get<IHttpResponseBodyFeature>()
            ?? throw new InvalidOperationException("machine-response-unavailable");
        using var buffer = new BoundedResponseStream();
        // Both Response.Body and Response.BodyWriter now target the same bounded
        // stream. CompleteAsync flushes pending PipeWriter bytes before hashing.
        var feature = new StreamResponseBodyFeature(buffer);
        context.Features.Set<IHttpResponseBodyFeature>(feature);
        byte[] body;
        try
        {
            try
            {
                if (apiAuthority is null)
                {
                    await LocalMcpEndpoints.HandleAsync(context);
                }
                else
                {
                    var refusal = context.RequestServices.GetRequiredService<ApiCredentialStore>().CurrentRefusal(apiAuthority);
                    if (refusal is not null)
                        await Error(context, 403, refusal);
                    else
                    {
                        context.Items[typeof(ApiCredentialRequestContext)] =
                            new ApiCredentialRequestContext(apiAuthority.Id, apiAuthority.Actor);
                        try { await LocalMcpEndpoints.HandleAsync(context); }
                        finally { context.Items.Remove(typeof(ApiCredentialRequestContext)); }
                    }
                }
                await feature.CompleteAsync();
                body = buffer.ToArray();
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                context.Abort();
                return;
            }
            catch
            {
                context.Response.StatusCode = 500;
                body = "{\"code\":\"machine-operation-failed\"}"u8.ToArray();
            }
        }
        finally { context.Features.Set<IHttpResponseBodyFeature>(original); }

        if (context.RequestAborted.IsCancellationRequested) { context.Abort(); return; }
        // HEAD has no wire body, even for an error. Sign those exact zero bytes.
        if (HttpMethods.IsHead(context.Request.Method)) body = [];
        context.Response.Headers.Remove("Transfer-Encoding");
        context.Response.Headers.Remove("Content-Encoding");
        context.Response.Headers.Remove("Set-Cookie");
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = body.Length;
        context.Response.Headers[apiAuthority is null ? "X-DVR-MCP-Response-Signature" : "X-DVR-API-Response-Signature"] = Hex(Mac(apiAuthority,
            "dvr-mcp-v1", "response", time, nonce,
            context.Response.StatusCode.ToString(CultureInfo.InvariantCulture), Hex(SHA256.HashData(body))));
        try { await original.Stream.WriteAsync(body, context.RequestAborted); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { context.Abort(); }
    }

    internal static async Task Error(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { code }, context.RequestAborted);
    }

    private static bool Single(StringValues values, out string value)
    {
        value = values.Count == 1 ? values[0] ?? "" : "";
        return value.Length != 0;
    }
    private static bool LowerHex(string value, int length) =>
        value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private sealed class BoundedResponseStream : MemoryStream
    {
        private const int Maximum = 256 * 1024;
        private void Check(int count)
        {
            if (count < 0 || Position > Maximum - count) throw new IOException("machine-response-too-large");
        }
        public override void Write(byte[] buffer, int offset, int count)
        { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer)
        { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value)
        { Check(1); base.WriteByte(value); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { cancellationToken.ThrowIfCancellationRequested(); Write(buffer, offset, count); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Write(buffer.Span); return ValueTask.CompletedTask; }
        public override void SetLength(long value)
        {
            if (value < 0 || value > Maximum) throw new IOException("machine-response-too-large");
            base.SetLength(value);
        }
    }
}
