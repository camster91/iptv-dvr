using System.Text.Json;
using Microsoft.Win32;

namespace Dvr.Host;

internal sealed record PlexLibrary(int Id, string? Type);

// Talking to the Plex server on this PC: where it is, and which of its libraries hold the DVR's folder.
internal static class PlexServer
{
    internal static HttpClient Client(IConfiguration config, TimeSpan timeout) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = Address(config), Timeout = timeout };

    // The sign-in token goes with every request. The one found on this computer only ever goes to the Plex on this
    // computer. A Plex elsewhere is used only with a token the owner entered for it.
    internal static Uri Address(IConfiguration config) =>
        Uri.TryCreate(config["Dvr:PlexServerUrl"], UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && (uri.IsLoopback || Entered(config) is not null)
            ? uri : new Uri("http://127.0.0.1:32400");

    private static string? Entered(IConfiguration config) => config["Dvr:PlexToken"] is { Length: > 0 } token ? token : null;

    internal static string? Token(IConfiguration config)
    {
        if (Entered(config) is { } entered) return entered;
        if (OperatingSystem.IsWindows())
        {
            using var registry = Registry.CurrentUser.OpenSubKey(@"Software\Plex, Inc.\Plex Media Server");
            return registry?.GetValue("PlexOnlineToken") is string { Length: > 0 } token ? token : null;
        }
        try { return OperatingSystem.IsMacOS() ? FromMac() : FromLinux(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or System.ComponentModel.Win32Exception) { return null; }
    }

    // Usually only the plex user may read this file; then the token has to be entered in Settings.
    private static string? FromLinux()
    {
        const string file = "Library/Application Support/Plex Media Server/Preferences.xml";
        foreach (var home in new[] { "/var/lib/plexmediaserver", "/var/snap/plexmediaserver/common" })
        {
            var path = Path.Combine(home, file);
            if (!File.Exists(path)) continue;
            using var reader = System.Xml.XmlReader.Create(path, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, MaxCharactersInDocument = 1_000_000 });
            if ((string?)System.Xml.Linq.XElement.Load(reader).Attribute("PlexOnlineToken") is { Length: > 0 } token) return token;
        }
        return null;
    }

    private static string? FromMac()
    {
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/defaults") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "read", "com.plexapp.plexmediaserver", "PlexOnlineToken" }) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var token = process.StandardOutput.ReadLineAsync();
        if (!process.WaitForExit(5000)) { process.Kill(); return null; }
        return process.ExitCode == 0 && token.Result?.Trim() is { Length: > 0 } found ? found : null;
    }

    // Where Plex finds the finished shows. Normally that is the DVR's Plex folder, unless something else moves them on from
    // there. Plex in a container, or on another computer, may know the DVR's folder under another name.
    internal static string? Root(IConfiguration config) => config["Dvr:PlexExportRoot"] is { Length: > 0 } && config["Dvr:PlexLibraryFolder"]?.Trim() is { Length: > 1 } final
        ? final.TrimEnd('/', '\\') : config["Dvr:PlexExportRoot"] is { Length: > 0 } && config["Dvr:PlexSeesFolderAs"]?.Trim() is { Length: > 1 } seen
        ? seen.TrimEnd('/', '\\') : config["Dvr:PlexExportRoot"] is { Length: > 0 } root && Path.IsPathFullyQualified(root)
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) : null;

    // Libraries made on the DVR's folder, or on a folder that contains it.
    internal static PlexLibrary[] Libraries(JsonElement answer, string root)
    {
        if (!answer.TryGetProperty("MediaContainer", out var container) || !container.TryGetProperty("Directory", out var sections)) return [];
        var found = new List<PlexLibrary>();
        foreach (var section in sections.EnumerateArray())
        {
            if (!section.TryGetProperty("Location", out var places) || !places.EnumerateArray().Any(p => p.TryGetProperty("path", out var path) && Holds(path.GetString(), root))) continue;
            if (!section.TryGetProperty("key", out var key)) continue;
            if (int.TryParse(key.ValueKind == JsonValueKind.Number ? key.GetRawText() : key.GetString(), out var id) && id > 0)
                found.Add(new(id, section.TryGetProperty("type", out var type) ? type.GetString() : null));
        }
        return found.ToArray();
    }

    private static bool Holds(string? library, string root)
    {
        if (string.IsNullOrWhiteSpace(library)) return false;
        static string Plain(string path) => path.Replace('\\', '/').TrimEnd('/') + "/";
        return Plain(root).StartsWith(Plain(library), StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<PlexLibrary[]> Libraries(HttpClient client, string root, string token, CancellationToken ct)
    {
        using var answer = await Get(client, "/library/sections", token, ct);
        return Libraries(answer.RootElement, root);
    }

    internal static async Task<JsonDocument> Get(HttpClient client, string path, string token, CancellationToken ct)
    {
        using var response = await Send(client, path, token, ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    internal static async Task<HttpResponseMessage> Send(HttpClient client, string path, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Plex-Token", token);
        request.Headers.Accept.ParseAdd("application/json");
        var response = await client.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new HttpRequestException("plex-refused", null, response.StatusCode);
    }
}
