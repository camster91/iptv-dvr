namespace Dvr.Host;

// Jellyfin or Emby. They share the few calls the DVR needs: "are you there" and "look for new files".
internal static class MediaServer
{
    internal sealed record Place(Uri Address, string Key);
    internal enum State { Fine, Refused, Away }

    internal static Place? Find(string state, IConfiguration config) =>
        AppSettings.Now(state, config, "MediaServerUrl") is { } text && Uri.TryCreate(text.TrimEnd('/') + "/", UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
        && AppSettings.Now(state, config, "MediaServerKey") is { Length: > 0 } key ? new(address, key.Trim()) : null;

    internal static HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };

    internal static Task<State> Check(HttpClient client, Place place, CancellationToken ct) => Send(client, place, HttpMethod.Get, "System/Info", ct);
    internal static Task<State> Rescan(HttpClient client, Place place, CancellationToken ct) => Send(client, place, HttpMethod.Post, "Library/Refresh", ct);

    private static async Task<State> Send(HttpClient client, Place place, HttpMethod method, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(place.Address, path));
        // Jellyfin reads the first one, Emby the second.
        request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{Uri.EscapeDataString(place.Key)}\"");
        request.Headers.TryAddWithoutValidation("X-Emby-Token", place.Key);
        try
        {
            using var answer = await client.SendAsync(request, ct);
            return answer.IsSuccessStatusCode ? State.Fine : (int)answer.StatusCode is 401 or 403 ? State.Refused : State.Away;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return State.Away; }
    }
}
