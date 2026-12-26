using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dvr.Core;

namespace Dvr.Host;

internal sealed record ProviderAccount(string Status, long? ExpiresMs, long? MaxConnections);

// What the provider itself tells us: refusals while recording, and twice a day the state of the account.
internal static class ProviderWatch
{
    internal const string Full = "source-connection-limited", Refused = "source-auth-rejected";
    private const long Day = 86_400_000;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS provider_events(id INTEGER PRIMARY KEY,at_ms INTEGER NOT NULL,source_id TEXT NOT NULL,channel_id TEXT NOT NULL,code TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS provider_events_recent ON provider_events(source_id,at_ms DESC);
        CREATE TABLE IF NOT EXISTS provider_accounts(source_id TEXT PRIMARY KEY,checked_ms INTEGER NOT NULL,status TEXT,expires_ms INTEGER,max_connections INTEGER,error TEXT);
        """);

    // Refusals about the whole account, not about one feed.
    internal static bool Refusal(string code) => code is Full or Refused;

    // Half a minute at first, then longer, never more than five minutes: enough to notice the account is free again
    // without hammering a provider that is already saying no.
    internal static TimeSpan Wait(int refusals, TimeSpan? retryAfter, double firstSeconds = 30)
    {
        if (retryAfter is { } asked) return TimeSpan.FromSeconds(Math.Clamp(asked.TotalSeconds, Math.Min(5, firstSeconds), 300));
        var seconds = Math.Min(300, firstSeconds * Math.Pow(2, Math.Clamp(refusals - 1, 0, 8)));
        return TimeSpan.FromSeconds(seconds * (0.85 + RandomNumberGenerator.GetInt32(0, 301) / 1000.0));
    }

    internal static void Note(DvrStore store, string channelId, string code)
    {
        store.Db.Execute("INSERT INTO provider_events(at_ms,source_id,channel_id,code) SELECT ?,source_id,id,? FROM channels WHERE id=?",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), code, channelId);
        store.Db.Execute("DELETE FROM provider_events WHERE id<=(SELECT MAX(id)-1000 FROM provider_events)");
    }

    // Most providers hand out playlist links that carry the account; the same server then answers for the account itself.
    internal static Uri? AccountAddress(Uri playlist)
    {
        if (!playlist.AbsolutePath.EndsWith("/get.php", StringComparison.OrdinalIgnoreCase)) return null;
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(playlist.Query);
        string? Value(string key) => query.TryGetValue(key, out var value) && value.ToString() is { Length: > 0 } text ? text : null;
        if (Value("username") is not { } user || Value("password") is not { } password) return null;
        return new UriBuilder(playlist)
        {
            Path = playlist.AbsolutePath[..^"get.php".Length] + "player_api.php",
            Query = $"username={Uri.EscapeDataString(user)}&password={Uri.EscapeDataString(password)}"
        }.Uri;
    }

    internal static ProviderAccount? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("user_info", out var user) || user.ValueKind != JsonValueKind.Object) return null;
        // Panels send numbers as text, as numbers, or not at all.
        long? Number(string key) => !user.TryGetProperty(key, out var value) ? null
            : value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number
            : value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out number) ? number : null;
        if (Number("auth") == 0) return new("refused", null, null);
        var status = user.TryGetProperty("status", out var said) && said.ValueKind == JsonValueKind.String ? said.GetString()!.Trim().ToLowerInvariant() : "active";
        if (status.Length is 0 or > 32) status = "active";
        return new(status, Number("exp_date") is > 0 and < 100_000_000_000 and { } seconds ? seconds * 1000 : null, Number("max_connections") is > 0 and { } most ? most : null);
    }

    // Neither an account nor an error when the playlist link doesn't carry an account.
    internal static async Task<(ProviderAccount? Account, string? Error)> AskAsync(Uri playlist, bool allowLoopback, CancellationToken ct)
    {
        if (AccountAddress(playlist) is not { } address) return (null, null);
        try
        {
            using var client = await SafeHttp.CreateAsync(address, allowLoopback, TimeSpan.FromSeconds(20), ct);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            using var response = await client.GetAsync(address, ct);
            if ((int)response.StatusCode is 401 or 403) return (new("refused", null, null), null);
            if (!response.IsSuccessStatusCode) return (null, "http-" + (int)response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            return Parse(json.RootElement) is { } account ? (account, null) : (null, "no-account-details");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // The address holds the account's password, so only the kind of failure is kept.
        catch (Exception ex) { return (null, ex.GetType().Name); }
    }

    internal static async Task CheckAsync(DvrStore store, string sourceId, bool allowLoopback, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (store.Db.Scalar<string>("SELECT playlist_ref FROM sources WHERE id=?", sourceId) is not { } reference) return;
        ProviderAccount? account; string? error;
        try { (account, error) = await AskAsync(InputPolicy.ParseSourceUrl(store.Secrets.Get(reference), allowLoopback), allowLoopback, ct); }
        catch (Exception ex) when (ex is IOException or ArgumentException or System.ComponentModel.Win32Exception or CryptographicException) { (account, error) = (null, "link-unreadable"); }
        // A link without an account is remembered as checked, so it isn't tried every few minutes.
        // What was known stays known when a check fails.
        store.Db.Execute("""
            INSERT INTO provider_accounts(source_id,checked_ms,status,expires_ms,max_connections,error) VALUES(?,?,?,?,?,?)
            ON CONFLICT(source_id) DO UPDATE SET checked_ms=excluded.checked_ms,error=excluded.error,
              status=CASE WHEN excluded.error IS NULL THEN excluded.status ELSE status END,
              expires_ms=CASE WHEN excluded.error IS NULL THEN excluded.expires_ms ELSE expires_ms END,
              max_connections=CASE WHEN excluded.error IS NULL THEN excluded.max_connections ELSE max_connections END
            """, sourceId, now, account?.Status, account?.ExpiresMs, account?.MaxConnections, error);
    }

    internal static IReadOnlyList<HealthWarning> Warnings(DvrStore store, DateTimeOffset utc)
    {
        var now = utc.ToUnixTimeMilliseconds(); var list = new List<HealthWarning>();
        var zone = HomeTime.Zone;
        foreach (var row in store.Db.Query("SELECT s.id,s.name,a.status,a.expires_ms,a.max_connections FROM provider_accounts a JOIN sources s ON s.id=a.source_id WHERE s.playlist_ref IS NOT NULL"))
        {
            var id = (string)row["id"]!; var name = (string)row["name"]!; var status = row["status"] as string;
            if (row["expires_ms"] is long expires)
            {
                var date = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(expires), zone).ToString("MMMM d", CultureInfo.InvariantCulture);
                if (expires <= now) { list.Add(new($"account-{id}-ended-{expires}", true, $"Your {name} account ended on {date}. Renew it, or nothing will record.")); continue; }
                var days = (int)Math.Ceiling((expires - now) / (double)Day);
                // One reminder each at two weeks, a week, three days and the last day.
                if (new[] { 1, 3, 7, 14 }.FirstOrDefault(limit => days <= limit) is > 0 and var step)
                    list.Add(new($"account-{id}-{expires}-{step}", days <= 3, $"Your {name} account ends on {date} ({(days == 1 ? "1 day" : days + " days")} left). Renew it to keep recording."));
            }
            if (status is not (null or "active")) list.Add(new($"account-{id}-{status}", true, $"{name} says your account isn't active. Check your subscription with them."));
            if (row["max_connections"] is long most && most < IngestPolicy.Max)
                list.Add(new($"account-{id}-streams-{most}", false, $"{name} allows {(most == 1 ? "1 stream" : most + " streams")} at once, but the DVR may use {IngestPolicy.Max}. Recordings that overlap could be refused."));
        }
        foreach (var row in store.Db.Query("""
            SELECT s.id,s.name,e.code,COUNT(*) AS times FROM provider_events e JOIN sources s ON s.id=e.source_id
            WHERE e.at_ms>? GROUP BY s.id,e.code HAVING COUNT(*)>=2
            """, now - 2 * 3_600_000))
            list.Add((string)row["code"]! == Full
                ? new($"full-{row["id"]}", false, $"{row["name"]} is refusing extra streams. Something else may be using your account. The DVR keeps trying.")
                : new($"refused-{row["id"]}", true, $"{row["name"]} is refusing to play channels. Check that your account is still active. The DVR keeps trying."));
        // Several channels failing at once with none working is the provider, not the channels.
        // A picture with holes or late sound still arrived, so the provider was up.
        foreach (var row in store.Db.Query($"""
            SELECT s.id,s.name,COUNT(DISTINCT h.channel_id) AS bad FROM feed_capture_samples h JOIN channels c ON c.id=h.channel_id JOIN sources s ON s.id=c.source_id
            WHERE h.observed_ms>? AND h.source_error IS NOT NULL AND h.source_error NOT IN ('{FeedDamage.Broken}','{FeedDamage.Slipped}') AND s.enabled=1
              AND NOT EXISTS(SELECT 1 FROM feed_capture_samples ok JOIN channels k ON k.id=ok.channel_id WHERE k.source_id=s.id AND (ok.source_error IS NULL OR ok.source_error IN ('{FeedDamage.Broken}','{FeedDamage.Slipped}')) AND ok.observed_ms>?)
            GROUP BY s.id HAVING COUNT(DISTINCT h.channel_id)>=3
            """, now - 1_800_000, now - 1_800_000))
            list.Add(new($"outage-{row["id"]}", true, $"{row["name"]} seems to be down: {row["bad"]} channels failed in the last half hour. Recordings keep retrying."));
        return list;
    }
}

internal sealed class ProviderWatchWorker(DvrStore store, IConfiguration config, ILogger<ProviderWatchWorker> logger) : BackgroundService
{
    private readonly TimeSpan firstCheck = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Dvr:ProviderCheckDelaySeconds", 120), 0, 3600));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(firstCheck, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
            do
            {
                try
                {
                    using var admission = store.Activity.TryEnter(out _);
                    if (admission is null) continue;
                    // Twice a day, or after an hour when the last try failed.
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    foreach (var row in store.Db.Query("""
                        SELECT s.id FROM sources s LEFT JOIN provider_accounts a ON a.source_id=s.id
                        WHERE s.playlist_ref IS NOT NULL AND COALESCE(a.checked_ms,0)<=?-CASE WHEN a.error IS NULL THEN 43200000 ELSE 3600000 END
                        """, now))
                        await ProviderWatch.CheckAsync(store, (string)row["id"]!, ProviderFeed.Fixture, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning("Provider account check failed {Type}", ex.GetType().Name); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
