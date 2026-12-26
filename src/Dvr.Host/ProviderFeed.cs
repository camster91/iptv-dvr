using System.Net;

namespace Dvr.Host;

internal sealed class FeedFailure(string code) : Exception { internal string Code { get; } = code; }

// Which plain-http servers one source may send us on to. Everything else must be https.
internal sealed record RedirectRules(IReadOnlySet<string>? Hosts = null, IPNetwork? Network = null)
{
    internal const int MaximumHops = 3;
    internal static RedirectRules For(IConfiguration config, string? sourceId) =>
        sourceId is null || sourceId != config["Dvr:ProviderHttpRedirectSourceId"] ? new() : new(
            new HashSet<string>((config["Dvr:ProviderHttpRedirectHosts"] ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase),
            RecorderService.ReadProviderRedirectNetwork(config["Dvr:ProviderHttpRedirectNetwork"]));

    // The next address to open, or null when this answer is not a redirect we may follow.
    internal Uri? Next(Uri from, HttpResponseMessage response, bool allowLoopback) => response.StatusCode == HttpStatusCode.Found
        ? RecorderService.ResolveRedirect(from, response.Headers.Location, allowLoopback, out _, Hosts, Network) : null;
}

// One open connection to a provider feed, for watching. Follows only the redirects the owner approved.
internal sealed class ProviderFeed : IDisposable
{
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private readonly HttpClient client;
    internal HttpResponseMessage Response { get; }
    private ProviderFeed(HttpClient client, HttpResponseMessage response) { this.client = client; Response = response; }
    public void Dispose() { Response.Dispose(); client.Dispose(); }

    internal static bool Fixture => string.Equals(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"), "true", StringComparison.OrdinalIgnoreCase);

    internal static async Task<ProviderFeed> Open(IConfiguration config, string sourceId, Uri uri, CancellationToken ct, TimeSpan? patience = null)
    {
        var rules = RedirectRules.For(config, sourceId);
        var visited = new HashSet<Uri>();
        while (visited.Count <= RedirectRules.MaximumHops && visited.Add(uri))
        {
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headers.CancelAfter(patience ?? Patience);
            var client = await SafeHttp.CreateAsync(uri, Fixture, Timeout.InfiniteTimeSpan, headers.Token);
            HttpResponseMessage? response = null;
            try
            {
                try { response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, headers.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new FeedFailure("live-provider-timeout"); }
                if (rules.Next(uri, response, Fixture) is { } next)
                {
                    uri = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw new FeedFailure("live-http-rejected");
                var opened = new ProviderFeed(client, response);
                response = null; client = null;
                return opened;
            }
            finally { response?.Dispose(); client?.Dispose(); }
        }
        throw new FeedFailure("live-http-rejected");
    }

    internal static async ValueTask<int> Read(Stream source, Memory<byte> bytes, KnownProviderSlate slate, CancellationToken ct, TimeSpan? patience = null)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        read.CancelAfter(patience ?? Patience);
        int count;
        try { count = await source.ReadAsync(bytes, read.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new FeedFailure("live-provider-timeout"); }
        catch (IOException) when (!ct.IsCancellationRequested) { throw new FeedFailure("live-provider-unreachable"); }
        if (count > 0 && slate.Observe(bytes.Span[..count])) throw new FeedFailure(KnownProviderSlate.Code);
        return count;
    }
}
