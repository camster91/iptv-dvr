using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dvr.Host;

internal sealed record PlexEpisode(string Show, int Season, int Episode, string? Title);

// A local copy of which TV episodes Plex already has, so followed shows skip repeats.
// Matching is by show title plus season/episode number, or by exact episode title.
internal static partial class PlexEpisodeIndex
{
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS plex_episodes(show_fold TEXT NOT NULL, season INTEGER NOT NULL, episode INTEGER NOT NULL, title_fold TEXT);
        CREATE INDEX IF NOT EXISTS plex_episodes_show ON plex_episodes(show_fold,season,episode);
        CREATE INDEX IF NOT EXISTS plex_episodes_title ON plex_episodes(show_fold,title_fold);
        CREATE TABLE IF NOT EXISTS plex_index_state(id INTEGER PRIMARY KEY CHECK(id=1), synced_ms INTEGER, shows INTEGER NOT NULL DEFAULT 0,
          episodes INTEGER NOT NULL DEFAULT 0, last_error TEXT);
        INSERT OR IGNORE INTO plex_index_state(id) VALUES(1);
        """);

    [GeneratedRegex(@"\s*\((?:\d{4}|US|UK|CA|AU)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShowSuffix();
    [GeneratedRegex(@"^(?:episode|ep\.?)\s*\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericTitle();

    internal static string ShowFold(string title) => FindFold.Normalize(ShowSuffix().Replace(title, ""));
    // Generic names like "Episode 12" say nothing about which episode it is.
    internal static string? TitleFold(string? title) =>
        string.IsNullOrWhiteSpace(title) || title.Trim().Length < 3 || GenericTitle().IsMatch(title.Trim()) ? null : FindFold.Normalize(title);

    // A remake can share the show name and the season/episode number with an older show ("Frasier" 1993 and
    // 2023), so a number doesn't count when both sides name the episode and the names clearly differ.
    // SQL used inside series checks. Expects aliases w (subscription), a (airing), n (episode number).
    internal const string NotInPlex = """
        NOT EXISTS(SELECT 1 FROM plex_episodes px WHERE px.show_fold=w.title_fold AND (
          (n.number IS NOT NULL AND px.season>0 AND px.season*1000+px.episode=n.number AND NOT (
            px.title_fold IS NOT NULL AND length(trim(COALESCE(a.subtitle,'')))>=3 AND dvr_fold(a.subtitle) NOT GLOB 'ep* [0-9]*'
            AND INSTR(dvr_title_search(px.title_fold),dvr_title_search(a.subtitle))=0
            AND INSTR(dvr_title_search(a.subtitle),dvr_title_search(px.title_fold))=0))
          OR (a.subtitle IS NOT NULL AND length(trim(a.subtitle))>=3 AND px.title_fold=dvr_fold(a.subtitle))))
        """;

    internal static void Replace(DvrStore store, IEnumerable<PlexEpisode> episodes) => store.Db.Transaction(() =>
    {
        store.Db.Execute("DELETE FROM plex_episodes");
        var shows = new HashSet<string>(StringComparer.Ordinal); var count = 0;
        foreach (var e in episodes)
        {
            var show = ShowFold(e.Show);
            if (show.Length == 0) continue;
            shows.Add(show); count++;
            store.Db.Execute("INSERT INTO plex_episodes(show_fold,season,episode,title_fold) VALUES(?,?,?,?)", show, e.Season, e.Episode, TitleFold(e.Title));
        }
        store.Db.Execute("UPDATE plex_index_state SET synced_ms=?,shows=?,episodes=?,last_error=NULL WHERE id=1",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), shows.Count, count);
    });

    internal static bool Has(DvrStore store, string show, int? number, string? subtitle) => store.Db.Scalar<long>(
        "SELECT NOT (" + NotInPlex + ") FROM (SELECT ? AS title_fold) w,(SELECT ? AS number) n,(SELECT ? AS subtitle) a",
        ShowFold(show), number, subtitle) == 1;

    internal static object Status(DvrStore store) => store.Db.Query("SELECT synced_ms,shows,episodes,last_error FROM plex_index_state WHERE id=1").Single();

    // Reads every episode of every TV library from Plex's JSON API.
    internal static async Task<IReadOnlyList<PlexEpisode>> FetchAsync(HttpClient client, string token, CancellationToken ct)
    {
        var result = new List<PlexEpisode>();
        using var sections = JsonDocument.Parse(await Get(client, "/library/sections", token, ct));
        if (!sections.RootElement.GetProperty("MediaContainer").TryGetProperty("Directory", out var directories)) return result;
        foreach (var section in directories.EnumerateArray())
        {
            if (!section.TryGetProperty("type", out var type) || type.GetString() != "show") continue;
            var key = section.GetProperty("key");
            var id = key.ValueKind == JsonValueKind.Number ? key.GetRawText() : key.GetString();
            if (!int.TryParse(id, out var sectionId) || sectionId <= 0) continue;
            using var all = JsonDocument.Parse(await Get(client, $"/library/sections/{sectionId}/all?type=4", token, ct));
            result.AddRange(ParseEpisodes(all.RootElement));
        }
        return result;
    }

    internal static IEnumerable<PlexEpisode> ParseEpisodes(JsonElement root)
    {
        if (!root.TryGetProperty("MediaContainer", out var container) || !container.TryGetProperty("Metadata", out var items)) yield break;
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("grandparentTitle", out var show) || show.GetString() is not { Length: > 0 } showTitle) continue;
            var season = item.TryGetProperty("parentIndex", out var s) && s.TryGetInt32(out var sv) ? sv : 0;
            var episode = item.TryGetProperty("index", out var e) && e.TryGetInt32(out var ev) ? ev : 0;
            var title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
            yield return new(showTitle, season, episode, title);
        }
    }

    private static async Task<string> Get(HttpClient client, string path, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Plex-Token", token);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }
}

internal sealed class PlexEpisodeIndexWorker(DvrStore store, IConfiguration config, ILogger<PlexEpisodeIndexWorker> logger) : BackgroundService
{
    private readonly bool enabled = config.GetValue("Dvr:SkipEpisodesInPlex", true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled) return;
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { return; }
        using var client = PlexServer.Client(config, TimeSpan.FromSeconds(60));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (PlexServer.Token(config) is { } token)
                {
                    var episodes = await PlexEpisodeIndex.FetchAsync(client, token, stoppingToken);
                    // An empty answer is more likely a Plex hiccup than an empty library; keep the old list.
                    if (episodes.Count > 0) PlexEpisodeIndex.Replace(store, episodes);
                    logger.LogInformation("Plex episode list refreshed: {Count} episodes", episodes.Count);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // Plex offline, restarting or answering oddly: keep the last good list and retry later.
                try { store.Db.Execute("UPDATE plex_index_state SET last_error=? WHERE id=1", ex.GetType().Name); } catch (NativeSqliteException) { }
            }
            try { await Task.Delay(TimeSpan.FromHours(6), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
