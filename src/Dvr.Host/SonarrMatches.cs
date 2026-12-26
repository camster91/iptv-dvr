using System.Net;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Dvr.Host;

internal static class SonarrMatches
{
    internal static bool Configured(IConfiguration config) => !string.IsNullOrWhiteSpace(config["Dvr:SonarrUrl"]) || !string.IsNullOrWhiteSpace(config["Dvr:SonarrConfigPath"]);

    // Sonarr as entered in Settings, or found through its own settings file. Null when neither is complete.
    internal static (Uri Address, string Key)? Connection(IConfiguration config)
    {
        if (config["Dvr:SonarrUrl"] is { Length: > 0 } url)
            return Uri.TryCreate(url.TrimEnd('/') + "/api/v3/", UriKind.Absolute, out var entered) && entered.Scheme is "http" or "https" && config["Dvr:SonarrApiKey"] is { Length: > 0 } secret
                ? (entered, secret) : null;
        if (config["Dvr:SonarrConfigPath"] is not { Length: > 0 } path) return null;
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 65536 });
        var local = XElement.Load(reader);
        var key = (string?)local.Element("ApiKey");
        if (string.IsNullOrWhiteSpace(key) || !int.TryParse((string?)local.Element("Port"), out var port) || port is < 1 or > 65535) return null;
        var prefix = ((string?)local.Element("UrlBase"))?.Trim('/') ?? "";
        if (prefix.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '/'))) return null;
        return (new UriBuilder("http", IPAddress.Loopback.ToString(), port, (prefix.Length == 0 ? "/" : "/" + prefix + "/") + "api/v3/").Uri, key);
    }

    internal static async Task<IResult> Read(IConfiguration config, IHttpClientFactory clients, DvrStore store, CancellationToken ct)
    {
        if (!Configured(config)) return Results.Ok(new { configured = false });
        try
        {
            if (Connection(config) is not var (address, key)) return Results.Problem(statusCode: 503, title: "Sonarr connection settings are incomplete.");
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "series"));
            request.Headers.Add("X-Api-Key", key);
            using var client = clients.CreateClient("sonarr-local");
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var monitored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var show in document.RootElement.EnumerateArray())
                if (show.TryGetProperty("monitored", out var flag) && flag.ValueKind == JsonValueKind.True &&
                    show.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String &&
                    title.GetString()?.Trim() is { Length: > 0 } name)
                    monitored.Add(name);
            var matches = store.Db.Query("""
                SELECT a.title,MIN(a.start_ms) next_start,COUNT(*) airings FROM guide_airings a
                JOIN source_guides g ON g.id=a.guide_id JOIN sources s ON s.id=g.source_id
                WHERE a.current=1 AND a.generation=s.catalog_generation AND s.enabled=1 AND a.end_ms>?
                GROUP BY a.title COLLATE NOCASE ORDER BY next_start,a.title COLLATE NOCASE
                """, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                .Where(row => monitored.Contains((string)row["title"]!))
                .Select(row => new { title = row["title"], airings = row["airings"] }).ToArray();
            return Results.Ok(new { configured = true, monitoredCount = monitored.Count, items = matches });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException or
            HttpRequestException or JsonException or InvalidOperationException or FormatException ||
            e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Results.Problem(statusCode: 503, title: "Could not read the local Sonarr library.");
        }
    }
}
