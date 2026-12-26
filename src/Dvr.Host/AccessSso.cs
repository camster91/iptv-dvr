using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

namespace Dvr.Host;

public sealed class AccessSso : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly object sync = new();
    private readonly HttpClient client;
    private readonly bool ownsClient;
    private readonly TimeProvider clock;
    private readonly Uri? endpoint;
    private readonly string issuer = string.Empty;
    private readonly string audience = string.Empty;
    private Snapshot? snapshot;
    private Flight? flight;
    private long? completedAt;
    private bool disposed;

    public string Email { get; }

    public AccessSso(IConfiguration config) : this(config, CreateClient(), TimeProvider.System, true) { }

    internal AccessSso(IConfiguration config, HttpClient client, TimeProvider clock)
        : this(config, client, clock, false) { }

    private AccessSso(IConfiguration config, HttpClient client, TimeProvider clock, bool ownsClient)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.ownsClient = ownsClient;
        ArgumentNullException.ThrowIfNull(config);
        Email = config["Dvr:AccessEmail"] ?? string.Empty;
        audience = config["Dvr:AccessAudience"] ?? string.Empty;
        string domain = config["Dvr:AccessTeamDomain"] ?? string.Empty;
        if (!ValidDomain(domain) || string.IsNullOrWhiteSpace(Email) || string.IsNullOrWhiteSpace(audience)) return;
        issuer = "https://" + domain.ToLowerInvariant();
        string? alternate = config["Dvr:AccessCertsUrl"];
        if (alternate is not null)
        {
            if (Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK") != "true" ||
                !ValidLoopback(alternate, out var fixture)) return;
            endpoint = fixture;
        }
        else endpoint = new Uri(issuer + "/cdn-cgi/access/certs", UriKind.Absolute);
    }

    private static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxConnectionsPerServer = 2,
        MaxResponseHeadersLength = 16,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<bool> ValidateAsync(string? token, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || endpoint is null) return false;
        string? kid;
        try { kid = ReadKid(token); }
        catch (Exception ex) when (ParsingFailure(ex)) { return false; }
        if (kid is null) return false;

        Snapshot? selected;
        Flight? admitted = null;
        bool start = false;
        lock (sync)
        {
            if (disposed || ct.IsCancellationRequested) return false;
            var now = clock.GetTimestamp();
            selected = snapshot;
            if (selected is null || clock.GetElapsedTime(selected.PublishedAt, now) >= CacheLifetime || !selected.Kids.Contains(kid))
            {
                selected = null;
                if (flight is null)
                {
                    if (completedAt is long completed && clock.GetElapsedTime(completed, now) < Cooldown) return false;
                    flight = new Flight(now);
                    start = true;
                }
                if (flight.Waiters >= 32) return false;
                admitted = flight;
                admitted.Waiters++;
            }
        }
        if (start) Start(admitted!);
        if (admitted is not null)
        {
            try
            {
                if (!await admitted.Completion.Task.WaitAsync(ct).ConfigureAwait(false)) return false;
                lock (sync)
                {
                    if (disposed) return false;
                    selected = snapshot;
                    if (selected is null || clock.GetElapsedTime(selected.PublishedAt, clock.GetTimestamp()) >= CacheLifetime || !selected.Kids.Contains(kid)) return false;
                }
            }
            catch (OperationCanceledException) { return false; }
            finally { lock (sync) admitted.Waiters--; }
        }
        if (ct.IsCancellationRequested || selected is null) return false;
        bool valid = AccessJwtPolicy.Validate(token, selected.Json, issuer, audience, Email,
            clock.GetUtcNow().ToUnixTimeSeconds());
        lock (sync) return valid && !disposed && !ct.IsCancellationRequested &&
            clock.GetElapsedTime(selected.PublishedAt, clock.GetTimestamp()) < CacheLifetime;
    }

    private void Start(Flight state)
    {
        ITimer timer;
        try
        {
            var elapsed = clock.GetElapsedTime(state.AdmittedAt, clock.GetTimestamp());
            if (elapsed >= Deadline)
            {
                Complete(state, null);
                return;
            }
            // Bound elapsed before subtraction; retain the original admission budget.
            var remaining = Deadline - (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero);
            if (remaining <= TimeSpan.Zero)
            {
                Complete(state, null);
                return;
            }
            timer = clock.CreateTimer(_ => Complete(state, null), null, remaining, Timeout.InfiniteTimeSpan);
        }
        catch
        {
            Complete(state, null);
            return;
        }
        bool launch;
        lock (sync)
        {
            launch = !state.Done;
            if (launch) state.Timer = timer;
        }
        if (!launch) { timer.Dispose(); return; }
        // A handler may execute synchronously before returning its task. Keep that work
        // off the admitting caller and timer callback paths.
        _ = Task.Run(() => FetchAsync(state));
    }

    private async Task FetchAsync(Flight state)
    {
        Snapshot? replacement = null;
        try
        {
            lock (sync)
            {
                if (state.Done || disposed || clock.GetElapsedTime(state.AdmittedAt, clock.GetTimestamp()) >= Deadline) return;
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, state.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var stream = await response.Content.ReadAsStreamAsync(state.Token).ConfigureAwait(false);
            using var body = new MemoryStream();
            byte[] buffer = new byte[4096];
            while (true)
            {
                int remaining = 65537 - checked((int)body.Length);
                if (remaining <= 0) throw new FormatException();
                int count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), state.Token).ConfigureAwait(false);
                if (count == 0) break;
                body.Write(buffer, 0, count);
                if (body.Length > 65536) throw new FormatException();
            }
            replacement = ReadSnapshot(body.ToArray());
        }
        catch (Exception)
        {
            // All transport, stream and parser failures fail closed; the old snapshot
            // is untouched. This also observes faults arriving after the deadline.
        }
        finally
        {
            Complete(state, replacement);
            await state.CancelAndDisposeAsync().ConfigureAwait(false);
        }
    }

    private void Complete(Flight state, Snapshot? replacement)
    {
        ITimer? timer;
        bool success;
        lock (sync)
        {
            if (state.Done) return;
            state.Done = true;
            var now = clock.GetTimestamp();
            success = !disposed && ReferenceEquals(flight, state) &&
                clock.GetElapsedTime(state.AdmittedAt, now) < Deadline && replacement is not null;
            if (success) snapshot = replacement! with { PublishedAt = now };
            completedAt = now;
            if (ReferenceEquals(flight, state)) flight = null;
            timer = state.Timer;
            state.Timer = null;
        }
        // No user continuation or cancellation callback runs under sync.
        state.Completion.TrySetResult(success);
        timer?.Dispose();
        _ = state.CancelAndDisposeAsync();
    }

    public void Dispose()
    {
        Flight? pending;
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            pending = flight;
            snapshot = null;
        }
        if (pending is not null) Complete(pending, null);
        // HttpClient disposal may invoke arbitrary handler cancellation callbacks.
        if (ownsClient) _ = Task.Run(() => { try { client.Dispose(); } catch (Exception) { } });
    }

    private sealed record Snapshot(string Json, HashSet<string> Kids, long PublishedAt);

    private sealed class Flight
    {
        internal readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource cancellation = new();
        private readonly object cancellationSync = new();
        private Task? cancellationTask;
        internal readonly CancellationToken Token;
        internal readonly long AdmittedAt;
        internal ITimer? Timer;
        internal int Waiters;
        internal bool Done;
        internal Flight(long admittedAt) { AdmittedAt = admittedAt; Token = cancellation.Token; }
        internal Task CancelAndDisposeAsync()
        {
            lock (cancellationSync)
                return cancellationTask ??= Task.Run(async () =>
                {
                    try { await cancellation.CancelAsync().ConfigureAwait(false); }
                    catch (Exception) { }
                    finally { cancellation.Dispose(); }
                });
        }
    }

    private static Snapshot ReadSnapshot(byte[] bytes)
    {
        using var document = Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("keys", out var keys) ||
            keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() is < 1 or > 32) throw new FormatException();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys.EnumerateArray())
        {
            if (key.ValueKind != JsonValueKind.Object || !Text(key, "kid", out var kid) || kid.Length > 128 || !ids.Add(kid) ||
                !Text(key, "kty", out var type) || type != "RSA" || !Optional(key, "alg", "RS256") ||
                !Optional(key, "use", "sig") || !Text(key, "n", out var n) || !Text(key, "e", out var e) ||
                n.Length is < 342 or > 683 || e.Length is < 2 or > 6) throw new FormatException();
            if (key.TryGetProperty("key_ops", out var ops))
            {
                if (ops.ValueKind != JsonValueKind.Array || ops.GetArrayLength() != 1 ||
                    ops[0].ValueKind != JsonValueKind.String || ops[0].GetString() != "verify") throw new FormatException();
            }
            byte[] modulus = Decode(n, 683), exponent = Decode(e, 6);
            if (modulus.Length is < 256 or > 512 || modulus[0] == 0 || (modulus[^1] & 1) == 0 ||
                exponent.Length is < 1 or > 4 || exponent[0] == 0) throw new FormatException();
            int bits = (modulus.Length - 1) * 8;
            for (int top = modulus[0]; top != 0; top >>= 1) bits++;
            uint value = 0;
            foreach (byte b in exponent) value = (value << 8) | b;
            if (bits is < 2048 or > 4096 || value < 3 || (value & 1) == 0) throw new FormatException();
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = exponent });
        }
        return new Snapshot(Utf8.GetString(bytes), ids, 0);
    }

    private static string? ReadKid(string? token)
    {
        if (token is null || token.Length is < 1 or > 8192) return null;
        foreach (char c in token) if (c > 127) return null;
        var parts = token.Split('.');
        if (parts.Length != 3 || parts[1].Length == 0 || parts[2].Length == 0) return null;
        using var document = Parse(Decode(parts[0], 8192));
        var header = document.RootElement;
        if (header.ValueKind != JsonValueKind.Object || header.TryGetProperty("crit", out _) ||
            !Text(header, "alg", out var alg) || alg != "RS256" || !Text(header, "kid", out var kid) || kid.Length > 128) return null;
        return kid;
    }

    private static bool ParsingFailure(Exception ex) => ex is JsonException or FormatException or ArgumentException or
        CryptographicException or InvalidOperationException or NotSupportedException;

    private static bool Text(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString()!;
        return value.Length != 0;
    }

    private static bool Optional(JsonElement element, string name, string expected) =>
        !element.TryGetProperty(name, out _) || (Text(element, name, out var value) && value == expected);

    private static byte[] Decode(string value, int limit)
    {
        if (value.Length == 0 || value.Length > limit || value.Length % 4 == 1) throw new FormatException();
        foreach (char c in value)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) throw new FormatException();
        byte[] bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
        if (Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') != value) throw new FormatException();
        return bytes;
    }

    private static JsonDocument Parse(byte[] bytes)
    {
        string text = Utf8.GetString(bytes);
        bool inString = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '"') { inString = !inString; continue; }
            if (!inString || text[i] != '\\') continue;
            if (++i >= text.Length) throw new FormatException();
            if (text[i] != 'u') continue;
            int code = Hex(text, i + 1);
            i += 4;
            if (code is >= 0xDC00 and <= 0xDFFF) throw new FormatException();
            if (code is < 0xD800 or > 0xDBFF) continue;
            if (i + 6 >= text.Length || text[i + 1] != '\\' || text[i + 2] != 'u') throw new FormatException();
            int low = Hex(text, i + 3);
            if (low is < 0xDC00 or > 0xDFFF) throw new FormatException();
            i += 6;
        }
        var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
        {
            AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 32
        });
        try { CheckTree(document.RootElement); return document; }
        catch { document.Dispose(); throw; }
    }

    private static int Hex(string text, int start)
    {
        if (start > text.Length - 4) throw new FormatException();
        int value = 0;
        for (int i = start; i < start + 4; i++)
        {
            char c = text[i];
            int digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
            if (digit < 0) throw new FormatException();
            value = (value << 4) | digit;
        }
        return value;
    }

    private static void CheckTree(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new FormatException();
                CheckTree(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) CheckTree(item);
        else if (element.ValueKind == JsonValueKind.String) _ = element.GetString();
    }

    private static bool ValidDomain(string domain)
    {
        const string suffix = ".cloudflareaccess.com";
        if (domain.Length > 253 || !domain.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
        string team = domain[..^suffix.Length];
        if (team.Length == 0) return false;
        foreach (string label in team.Split('.'))
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            foreach (char c in label)
                if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-')) return false;
        }
        return true;
    }

    private static bool ValidLoopback(string raw, out Uri? uri)
    {
        uri = null;
        const string prefix = "http://";
        if (!raw.StartsWith(prefix, StringComparison.Ordinal)) return false;
        foreach (char c in raw) if (c <= 32 || c >= 127 || c is '\\' or '?' or '#') return false;
        int slash = raw.IndexOf('/', prefix.Length);
        string authority = slash < 0 ? raw[prefix.Length..] : raw[prefix.Length..slash];
        if (authority != "127.0.0.1")
        {
            const string hostPort = "127.0.0.1:";
            if (!authority.StartsWith(hostPort, StringComparison.Ordinal)) return false;
            string port = authority[hostPort.Length..];
            if (port.Length is < 1 or > 5) return false;
            int number = 0;
            foreach (char c in port)
            {
                if (c is < '0' or > '9') return false;
                number = number * 10 + c - '0';
            }
            if (number is < 1 or > 65535) return false;
        }
        return Uri.TryCreate(raw, UriKind.Absolute, out uri) && uri.Scheme == "http" &&
            uri.Host == "127.0.0.1" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
    }
}
