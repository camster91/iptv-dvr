using System.Text;
using System.Text.Json;
using System.Xml;

namespace Dvr.Host;

// Once a complete episode is in Plex, tells Sonarr to stop looking for that one episode, so it isn't downloaded as well.
// Only its "monitored" mark changes. It is put back when the owner says the recording was the wrong show.
internal static class SonarrLink
{
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS sonarr_episodes(recording_id TEXT PRIMARY KEY,state TEXT NOT NULL,episode_id INTEGER,at_ms INTEGER NOT NULL);
        """);

    internal static async Task RunAsync(DvrStore store, HttpClient client, Uri address, string key, long now, CancellationToken ct)
    {
        async Task<JsonDocument> Ask(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(address, path));
            request.Headers.Add("X-Api-Key", key);
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            return JsonDocument.Parse(bytes.Length == 0 ? "null"u8.ToArray() : bytes);
        }
        async Task Monitor(long episode, bool monitored) => (await Ask(HttpMethod.Put, "episode/monitor", new { episodeIds = new[] { episode }, monitored })).Dispose();
        void Save(object? id, string state, long? episode = null) => store.Db.Execute("""
            INSERT INTO sonarr_episodes(recording_id,state,episode_id,at_ms) VALUES(?,?,?,?) ON CONFLICT(recording_id) DO UPDATE SET state=excluded.state,at_ms=excluded.at_ms
            """, id, state, episode, now);

        foreach (var row in store.Db.Query("""
            SELECT s.recording_id,s.episode_id FROM sonarr_episodes s JOIN recording_content_reviews v ON v.recording_id=s.recording_id
            WHERE s.state='told' AND v.reason IN ('wrong-programme','known-provider-slate')
            """))
        {
            await Monitor((long)row["episode_id"]!, true);
            Save(row["recording_id"], "undone");
        }

        var wanted = store.Db.Query("""
            SELECT r.id,p.title,a.subtitle,COALESCE(n.booked_number,n.number) AS number FROM recordings r JOIN plex_exports x ON x.recording_id=r.id AND x.state='delivered'
            JOIN jobs j ON j.id=r.job_id JOIN programmes p ON p.id=j.programme_id JOIN series_airing_numbers n ON n.airing_id=p.airing_id
            LEFT JOIN guide_airings a ON a.id=p.airing_id JOIN recording_checks k ON k.recording_id=r.id AND (k.code IS NULL OR k.dismissed=1)
            WHERE r.status='complete' AND r.finished_ms>? AND COALESCE(n.booked_number,n.number) IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM sonarr_episodes s WHERE s.recording_id=r.id)
              AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=r.id AND v.reason<>'reviewed-ok')
            ORDER BY r.finished_ms LIMIT 50
            """, now - 30L * 86_400_000);
        if (wanted.Count == 0) return;
        using var library = await Ask(HttpMethod.Get, "series");
        var shows = library.RootElement.EnumerateArray().Select(s => (Fold: PlexEpisodeIndex.ShowFold(s.GetProperty("title").GetString() ?? ""), Id: s.GetProperty("id").GetInt64())).ToLookup(s => s.Fold, s => s.Id);
        foreach (var row in wanted)
        {
            ct.ThrowIfCancellationRequested();
            var matches = shows[PlexEpisodeIndex.ShowFold((string)row["title"]!)].ToArray();
            // Two shows with one name: no telling which is meant.
            if (matches.Length != 1) { Save(row["id"], "not-there"); continue; }
            var number = (long)row["number"]!;
            using var episodes = await Ask(HttpMethod.Get, FormattableString.Invariant($"episode?seriesId={matches[0]}&seasonNumber={number / 1000}"));
            var episode = episodes.RootElement.EnumerateArray().FirstOrDefault(e => e.GetProperty("seasonNumber").GetInt64() == number / 1000 && e.GetProperty("episodeNumber").GetInt64() == number % 1000);
            if (episode.ValueKind != JsonValueKind.Object || Differs(episode.TryGetProperty("title", out var title) ? title.GetString() : null, row["subtitle"] as string)) { Save(row["id"], "not-there"); continue; }
            if (!episode.GetProperty("monitored").GetBoolean() || episode.GetProperty("hasFile").GetBoolean()) { Save(row["id"], "not-needed"); continue; }
            var id = episode.GetProperty("id").GetInt64();
            await Monitor(id, false);
            Save(row["id"], "told", id);
        }
    }

    // Guides and Sonarr sometimes number episodes differently. Two clearly different names settle it.
    internal static bool Differs(string? theirs, string? ours)
    {
        if (PlexEpisodeIndex.TitleFold(theirs) is not { } a || PlexEpisodeIndex.TitleFold(ours) is not { } b) return false;
        static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit));
        return !Letters(a).Contains(Letters(b), StringComparison.Ordinal) && !Letters(b).Contains(Letters(a), StringComparison.Ordinal);
    }
}

internal sealed class SonarrLinkWorker(DvrStore store, IConfiguration config, IHttpClientFactory clients, ILogger<SonarrLinkWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                if (!Helpers.On(store, Helpers.Sonarr) || store.Db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='plex_exports'") == 0
                    || SonarrMatches.Connection(config) is not var (address, key)) continue;
                using var client = clients.CreateClient("sonarr-local");
                await SonarrLink.RunAsync(store, client, address, key, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            // Sonarr may be off or restarting. Try again next time.
            catch (Exception ex) { logger.LogDebug("Sonarr was not updated ({Type})", ex.GetType().Name); }
        }
    }
}
