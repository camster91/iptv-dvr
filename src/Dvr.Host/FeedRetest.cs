namespace Dvr.Host;

// Overnight, when nothing is recording, briefly open feeds that have been failing
// and note whether they work now. Results show on the Channels page.
internal static class FeedRetest
{
    internal const int NightlyLimit = 20;
    internal static readonly TimeSpan QuietBefore = TimeSpan.FromMinutes(30);

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS feed_retests(channel_id TEXT PRIMARY KEY, tested_ms INTEGER NOT NULL, outcome TEXT NOT NULL, code TEXT NOT NULL);
        """);

    internal static bool IsOvernight(DateTimeOffset utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(utc, zone);
        return local.Hour is >= 2 and < 5;
    }

    // Weak: in the last 30 days, its most recent recording cut out, or it failed more often than it worked.
    // Skips feeds already re-tested in the last 20 hours and feeds that are switched off.
    internal static IReadOnlyList<string> Weak(DvrStore store, long nowMs) => store.Db.Query("""
        WITH recent AS (
          SELECT channel_id,COUNT(*) AS runs,COUNT(source_error) AS errors,MAX(observed_ms) AS last_ms
          FROM feed_capture_samples WHERE observed_ms>? GROUP BY channel_id
        )
        SELECT r.channel_id FROM recent r JOIN channels c ON c.id=r.channel_id AND c.enabled=1
        WHERE (r.errors*2>r.runs OR EXISTS(SELECT 1 FROM feed_capture_samples x WHERE x.channel_id=r.channel_id
                 AND x.observed_ms=r.last_ms AND x.source_error IS NOT NULL))
          AND NOT EXISTS(SELECT 1 FROM feed_retests t WHERE t.channel_id=r.channel_id AND t.tested_ms>?)
        ORDER BY r.last_ms DESC LIMIT ?
        """, nowMs - 30L * 86_400_000, nowMs - 20L * 3_600_000, NightlyLimit).Select(r => (string)r["channel_id"]!).ToArray();

    internal static bool Quiet(DvrStore store, long nowMs) => store.Db.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM jobs WHERE state IN ('recording','finalizing') OR (state='scheduled' AND start_ms<? AND end_ms>?))
        """, nowMs + (long)QuietBefore.TotalMilliseconds, nowMs) == 0;

    internal static void Save(DvrStore store, string channelId, FeedProbeResult result) => store.Db.Execute("""
        INSERT INTO feed_retests(channel_id,tested_ms,outcome,code) VALUES(?,?,?,?)
        ON CONFLICT(channel_id) DO UPDATE SET tested_ms=excluded.tested_ms,outcome=excluded.outcome,code=excluded.code
        """, channelId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), result.Outcome.ToString().ToLowerInvariant(), result.Code);
}

internal sealed class FeedRetestWorker(DvrStore store, IConfiguration config, StreamBoard streams, ProcessSupervisor supervisor, ILogger<FeedRetestWorker> logger) : BackgroundService
{
    private readonly bool enabled = config.GetValue("Dvr:OvernightFeedRetest", true);
    private readonly TimeZoneInfo zone = HomeTime.Zone;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (FeedRetest.IsOvernight(DateTimeOffset.UtcNow, zone)) await RunOnce(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Overnight feed re-test failed {Type}", ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunOnce(CancellationToken ct)
    {
        foreach (var channel in FeedRetest.Weak(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
        {
            var now = DateTimeOffset.UtcNow;
            if (!FeedRetest.IsOvernight(now, zone) || !FeedRetest.Quiet(store, now.ToUnixTimeMilliseconds())) return;
            using var admission = store.Activity.TryEnter(out _);
            if (admission is null) return;
            FeedTest.Result result;
            using (var slot = streams.TryCheck(1, ct, channelId: channel)) // only while nothing else is using the provider
            {
                if (slot is null) return;
                try { result = await FeedTest.Run(store, config, supervisor, channel, slot.Dispose, slot.Token, ct); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; }
            }
            if (result.Outcome != "unknown") FeedQuality.Save(store, channel, result.Picture, result.Outcome, result.Code, result.Waited);
            // It can answer and still be no use, with a frozen picture for example.
            FeedRetest.Save(store, channel, result.Outcome == "bad" ? new(FeedProbeOutcome.Dead, result.Code) : result.Probe);
            logger.LogInformation("Overnight re-test of feed {Channel}: {Outcome}", channel, result.Outcome);
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
        }
    }
}
