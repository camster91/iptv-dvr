using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dvr.Host;

// Messages to the owner's phone or chat: Telegram, or any web address that takes a message (Discord, Slack, ntfy, Home Assistant).
// Set on the Settings page and read each time, so a change works at once.
internal static partial class Alerts
{
    internal sealed record Places(string? TelegramToken, string? TelegramChat, Uri? Webhook)
    {
        internal bool Telegram => TelegramToken is not null && TelegramChat is not null;
        internal bool Any => Telegram || Webhook is not null;
    }

    internal static void Initialize(NativeSqlite db) =>
        db.Execute("CREATE TABLE IF NOT EXISTS recording_notices(recording_id TEXT PRIMARY KEY,at_ms INTEGER NOT NULL) WITHOUT ROWID");

    [GeneratedRegex(@"^\d{3,20}:[A-Za-z0-9_-]{10,100}$")] internal static partial Regex BotToken();
    [GeneratedRegex(@"^(-?\d{1,20}|@[A-Za-z0-9_]{3,64})$")] internal static partial Regex ChatId();

    internal static Uri? Web(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? uri : null;

    internal static Places To(DvrStore store, IConfiguration config)
    {
        string? Value(string key) => AppSettings.Now(store.StateRoot, config, key) is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        return new(Value("TelegramBotToken"), Value("TelegramChatId"), Web(Value("AlertWebhook")));
    }

    // Null when it arrived everywhere, otherwise what the owner can do about it. The answer never holds a token or an address.
    internal static async Task<string?> Send(Places places, string text, HttpMessageHandler? handler, CancellationToken ct)
    {
        if (!places.Any) return "No alerts are set up yet.";
        using var client = handler is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(20);
        var problems = new List<string>();
        async Task Try(string where, Func<Task<HttpResponseMessage>> post, Func<int, string?> meaning)
        {
            try
            {
                using var answer = await post();
                if (!answer.IsSuccessStatusCode) problems.Add(meaning((int)answer.StatusCode) ?? $"{where} refused the message (error {(int)answer.StatusCode}).");
            }
            // The exception's own text can contain the address with its token.
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested) { problems.Add($"{where} could not be reached."); }
        }
        if (places.Telegram) await Try("Telegram", () => client.PostAsync($"https://api.telegram.org/bot{places.TelegramToken}/sendMessage",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["chat_id"] = places.TelegramChat!, ["text"] = Short(text, 4000), ["disable_web_page_preview"] = "true" }), ct),
            status => status switch { 401 or 404 => "Telegram doesn\u2019t know that bot token.", 400 or 403 => "Telegram can\u2019t write to that chat. Send your bot a message first, then check the chat ID.", _ => null });
        if (places.Webhook is { } web) await Try("The web address", () => client.PostAsync(web, Body(web, text), ct), _ => null);
        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    // Each service reads the message from a field of its own; the rest get all of them.
    private static HttpContent Body(Uri web, string text)
    {
        bool At(string host) => web.Host.Equals(host, StringComparison.OrdinalIgnoreCase) || web.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);
        if (At("discord.com") || At("discordapp.com")) return JsonContent.Create(new { content = Short(text, 1900), allowed_mentions = new { parse = Array.Empty<string>() } });
        if (At("slack.com")) return JsonContent.Create(new { text = Short(text, 4000) });
        if (web.Host.StartsWith("ntfy", StringComparison.OrdinalIgnoreCase)) return new StringContent(Short(text, 3500));
        return JsonContent.Create(new { title = "DVR", text, message = text, content = text });
    }

    private static string Short(string text, int most) => text.Length <= most ? text : string.Concat(text.AsSpan(0, most - 1), "\u2026");

    // Recordings that went wrong lately and haven't been mentioned. A few minutes of patience, so the message can say whether the show is booked again.
    internal static IReadOnlyList<HistoryEntry> UnsentRecordings(DvrStore store, long now)
    {
        const long wait = 6 * 60_000;
        var told = store.Db.Query("SELECT recording_id FROM recording_notices").Select(r => (string)r["recording_id"]!).ToHashSet(StringComparer.Ordinal);
        return History.Problems(store, now - 7L * 86_400_000, now).Where(e => e.Kind == History.Problem && e.AtMs <= now - wait && !told.Contains(e.Id)).ToArray();
    }

    internal static void Told(DvrStore store, IEnumerable<HistoryEntry> entries, long now)
    {
        foreach (var entry in entries) store.Db.Execute("INSERT OR IGNORE INTO recording_notices(recording_id,at_ms) VALUES(?,?)", entry.Id, now);
        store.Db.Execute("DELETE FROM recording_notices WHERE at_ms<?", now - 30L * 86_400_000);
    }

    // One round: new warnings and new failed recordings in one message. Returns what went wrong with sending it.
    internal static async Task<string?> Round(DvrStore store, Places places, HttpMessageHandler? handler, DateTimeOffset at, CancellationToken ct)
    {
        var now = at.ToUnixTimeMilliseconds();
        var recordings = UnsentRecordings(store, now);
        // Whoever sets this up later wants to hear about new trouble, not about last week's.
        if (!places.Any) { Told(store, recordings, now); return null; }
        var warnings = HealthWarnings.Unsent(store, HealthWarnings.List(store, at), now);
        if (recordings.Count == 0 && warnings.Count == 0) return null;
        const int most = 10;
        var lines = warnings.Select(w => w.Text).Concat(recordings.Take(most).Select(e => $"{e.Title} ({History.When(e.AtMs)}): {e.Text}")).ToList();
        if (recordings.Count > most) lines.Add($"And {recordings.Count - most} more. See History in the DVR.");
        var problem = await Send(places, "\u26a0\ufe0f DVR\n" + string.Join("\n", lines.Select(line => "\u2022 " + line)), handler, ct);
        if (problem is not null) return problem;
        HealthWarnings.Sent(store, warnings, now); Told(store, recordings, now);
        return null;
    }
}

internal sealed class AlertWorker(DvrStore store, IConfiguration config, ILogger<AlertWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (await Alerts.Round(store, Alerts.To(store, config), null, DateTimeOffset.UtcNow, stoppingToken) is { } problem) logger.LogWarning("An alert was not sent. {Problem}", problem);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("The alerts step did not finish ({Type})", ex.GetType().Name); }
        }
    }
}
