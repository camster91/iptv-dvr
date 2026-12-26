using System.Text.Json;

namespace Dvr.Host;

internal sealed record PlexViewItem(string File, long ViewCount);

// Reads from Plex which delivered recordings have been watched there, so the Cleanup page can offer them.
// Nothing is ever written to Plex here.
internal static class PlexViews
{
    internal static Dictionary<string, string> Exports(DvrStore store) =>
        store.Db.Query("SELECT recording_id,filename FROM plex_exports WHERE state='delivered'")
            .GroupBy(r => Path.GetFileName((string)r["filename"]!), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (string)g.First()["recording_id"]!, StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<PlexViewItem> ParseItems(JsonElement root)
    {
        if (!root.TryGetProperty("MediaContainer", out var container) || !container.TryGetProperty("Metadata", out var items)) yield break;
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("Media", out var media)) continue;
            var views = item.TryGetProperty("viewCount", out var c) && c.TryGetInt64(out var count) ? count : 0;
            foreach (var m in media.EnumerateArray())
                if (m.TryGetProperty("Part", out var parts))
                    foreach (var part in parts.EnumerateArray())
                        if (part.TryGetProperty("file", out var file) && file.GetString() is { Length: > 0 } path)
                            yield return new(path, views);
        }
    }
}

internal sealed class PlexViewsWorker(DvrStore store, IConfiguration config, ILogger<PlexViewsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (PlexServer.Root(config) is not { } root) return;
        using var client = PlexServer.Client(config, TimeSpan.FromSeconds(30));
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            try { await ReadOnce(client, root, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogDebug("Plex view counts skipped {Type}", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ReadOnce(HttpClient client, string root, CancellationToken ct)
    {
        if (store.Db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='plex_exports'") == 0) return;
        if (PlexServer.Token(config) is not { } token) return;
        var exports = PlexViews.Exports(store);
        if (exports.Count == 0) return;
        foreach (var library in await PlexServer.Libraries(client, root, token, ct))
        {
            using var all = await PlexServer.Get(client, $"/library/sections/{library.Id}/all" + (library.Type == "show" ? "?type=4" : ""), token, ct);
            foreach (var item in PlexViews.ParseItems(all.RootElement))
                if (exports.TryGetValue(Path.GetFileName(item.File), out var recording))
                    CleanupCandidates.NotePlexViews(store, recording, item.ViewCount);
        }
    }
}
