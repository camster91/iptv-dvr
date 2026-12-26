using System.Text.Json;

namespace Dvr.Host;

// Asks Plex, Jellyfin or Emby to look again whenever the DVR has added, replaced or removed a file, so a recording shows up within seconds.
internal sealed class LibraryRefresh(DvrStore store, IConfiguration config, ILogger<LibraryRefresh> logger) : BackgroundService
{
    private string? scanned, scannedElsewhere;
    private bool told;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (PlexServer.Root(config) is not { } root) return;
        using var client = PlexServer.Client(config, TimeSpan.FromSeconds(5));
        using var other = MediaServer.Client();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await RunOnce(client, root, () => PlexServer.Token(config), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
                or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
            {
                // Plex can be offline or restarting. Retry on the next tick.
            }
            if (MediaServer.Find(store.StateRoot, config) is { } place) await TellOther(other, place, stoppingToken);
        }
    }

    internal async Task RunOnce(HttpClient client, string root, Func<string?> token, CancellationToken ct)
    {
        var files = PublishedFiles();
        if (files == scanned || scanned is null && files.Length == 0 || token() is not { } key) return;
        var libraries = await PlexServer.Libraries(client, root, key, ct);
        if (libraries.Length == 0 && !told) logger.LogWarning("No Plex library includes {Folder}, so recordings won't show up in Plex. If shows are moved on from there, enter the folder they end up in under Settings, Plex, Jellyfin or Emby.", root);
        told = libraries.Length == 0;
        foreach (var library in libraries)
            (await PlexServer.Send(client, $"/library/sections/{library.Id}/refresh?path={Uri.EscapeDataString(root)}", key, ct)).Dispose();
        if (libraries.Length > 0) scanned = files;
    }

    // Jellyfin and Emby scan all their libraries; they skip what hasn't changed. Asked again until it works.
    internal async Task TellOther(HttpClient client, MediaServer.Place place, CancellationToken ct)
    {
        var files = PublishedFiles();
        if (files == scannedElsewhere || scannedElsewhere is null && files.Length == 0) return;
        if (await MediaServer.Rescan(client, place, ct) is MediaServer.State.Fine) scannedElsewhere = files;
    }

    private string PublishedFiles()
    {
        var names = new List<string>();
        foreach (var table in new[] { "plex_growing_exports", "plex_exports" })
        {
            if (store.Db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?", table) == 0) continue;
            var state = table == "plex_growing_exports" ? "live" : "delivered";
            names.AddRange(store.Db.Query($"SELECT filename,file_id FROM {table} WHERE state=? ORDER BY filename", state)
                .Select(row => row["filename"] + "|" + row["file_id"]));
        }
        return string.Join('\n', names);
    }
}
