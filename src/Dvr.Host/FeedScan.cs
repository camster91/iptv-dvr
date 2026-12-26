namespace Dvr.Host;

// Opens one copy of a station for about 20 seconds and says whether it is good: it opens, the picture moves,
// there is sound, and a viewer wouldn't sit waiting.
internal static class FeedTest
{
    internal const double Seconds = 20;
    private const double TooMuchWaiting = 5;
    // Enough for 20 seconds of 4K.
    private const int MostBytes = 64 * 1024 * 1024;

    internal sealed record Result(FeedProbeResult Probe, FeedPicture? Picture, double Waited, string Outcome, string Code);

    // The provider's stream is closed (and "close" run) before the measuring starts.
    internal static async Task<Result> Run(DvrStore store, IConfiguration config, ProcessSupervisor supervisor, string channelId, Action close, CancellationToken stream, CancellationToken ct, double seconds = Seconds)
    {
        var sample = new FeedSample(seconds, MostBytes);
        var probe = await PreRollFeedCheck.CheckAsync(store, channelId, null, ProviderFeed.Fixture, stream, config, sample);
        close();
        stream = ct;
        var picture = probe.Outcome == FeedProbeOutcome.Alive ? await FeedQuality.Measure(sample.Data, config, supervisor, full: true, stream) : null;
        var tools = config["Dvr:FfprobePath"] is { Length: > 0 };
        var (outcome, code) = Judge(probe, picture, sample.Waited, tools);
        return new(probe, picture, sample.Waited, outcome, code);
    }

    internal static (string Outcome, string Code) Judge(FeedProbeResult probe, FeedPicture? picture, double waited, bool measured) => probe.Outcome switch
    {
        FeedProbeOutcome.Unknown => ("unknown", probe.Code),
        FeedProbeOutcome.Dead => ("bad", probe.Code == KnownProviderSlate.Code ? "unavailable-card" : "not-opening"),
        _ when picture is null && measured => ("bad", "no-picture"),
        _ when picture?.Moving == false => ("bad", "frozen"),
        _ when picture?.Sound == false => ("bad", "no-sound"),
        _ when waited >= TooMuchWaiting => ("bad", "buffering"),
        _ => ("good", "ok")
    };
}

// Once a week, overnight: every copy of the stations on the Plex list and of those with bookings.
internal static class FeedScan
{
    private const int CopiesPerStation = 6;
    private const long Week = 7L * 86_400_000;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS feed_scans(id INTEGER PRIMARY KEY AUTOINCREMENT,started_ms INTEGER NOT NULL,finished_ms INTEGER,by_hand INTEGER NOT NULL DEFAULT 0);
        """);

    // 1 to 6 in the morning, when the fewest shows are on.
    internal static bool Overnight(DateTimeOffset utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(utc, zone).Hour is >= 1 and < 6;

    internal static (long Id, long Started, bool ByHand)? Current(DvrStore store) =>
        store.Db.Query("SELECT id,started_ms,by_hand FROM feed_scans WHERE finished_ms IS NULL ORDER BY id DESC LIMIT 1").SingleOrDefault() is { } row
            ? ((long)row["id"]!, (long)row["started_ms"]!, (long)row["by_hand"]! == 1) : null;

    // The scan starts in the night before Sunday, so the Sunday note has fresh results. The very first may start any night.
    internal static bool Due(DvrStore store, DateTimeOffset utc, TimeZoneInfo zone)
    {
        if (!Overnight(utc, zone)) return false;
        var last = store.Db.Scalar<long?>("SELECT MAX(started_ms) FROM feed_scans");
        if (last is null) return true;
        var age = utc.ToUnixTimeMilliseconds() - last.Value;
        return age > 9 * Week / 7 || age > 2 * Week / 7 && TimeZoneInfo.ConvertTime(utc, zone).DayOfWeek == DayOfWeek.Sunday;
    }

    internal static void Start(DvrStore store, bool byHand) => store.Db.Transaction(() =>
    {
        if (Current(store) is { } running) { if (byHand) store.Db.Execute("UPDATE feed_scans SET by_hand=1 WHERE id=?", running.Id); return; }
        store.Db.Execute("INSERT INTO feed_scans(started_ms,by_hand) VALUES(?,?)", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), byHand ? 1 : 0);
    });

    internal static void Finish(DvrStore store, long id) => store.Db.Execute("UPDATE feed_scans SET finished_ms=? WHERE id=?", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id);

    // Every copy to test, in order: booked stations first, then the Plex list from the top.
    internal static string[] Copies(DvrStore store, IEnumerable<string> plexStations)
    {
        var booked = store.Db.Query("""
            SELECT DISTINCT g.id FROM jobs j JOIN channels c ON c.id=j.channel_id JOIN source_guides g ON g.source_id=c.source_id AND g.guide_key=c.guide_key
            WHERE j.state='scheduled' ORDER BY g.id
            """).Select(r => (string)r["id"]!);
        var copies = new List<string>();
        foreach (var station in booked.Concat(plexStations).Distinct(StringComparer.Ordinal))
            copies.AddRange(store.Db.Query("""
                SELECT c.id FROM source_guides g JOIN sources s ON s.id=g.source_id AND s.enabled=1
                JOIN guide_eligible_channels c ON c.source_id=g.source_id AND c.guide_key=g.guide_key AND c.enabled=1
                  AND c.catalog_state='active' AND c.guide_override_state<>'cleared' AND c.last_seen_generation=s.catalog_generation
                """ + FeedQuality.Join + " WHERE g.id=? ORDER BY " + FeedQuality.Tier + " DESC,(c.id=g.anchor_channel_id) DESC,c.id LIMIT ?", station, CopiesPerStation)
                .Select(r => (string)r["id"]!));
        return copies.Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static object Report(DvrStore store, IReadOnlyList<PlexChannel> list)
    {
        var scan = store.Db.Query("SELECT started_ms,finished_ms FROM feed_scans ORDER BY id DESC LIMIT 1").SingleOrDefault();
        if (scan is null) return new { state = "never", startedMs = (long?)null, finishedMs = (long?)null, copies = 0, tested = 0, good = 0, bad = 0, noWorkingCopy = Array.Empty<string>() };
        var started = (long)scan["started_ms"]!;
        var totals = Count(store, list, started);
        return new { state = scan["finished_ms"] is null ? "running" : "done", startedMs = (long?)started, finishedMs = scan["finished_ms"] as long?,
            copies = totals.Copies, tested = totals.Good + totals.Bad, good = totals.Good, bad = totals.Bad, noWorkingCopy = totals.Broken };
    }

    private static (int Copies, int Good, int Bad, string[] Broken) Count(DvrStore store, IReadOnlyList<PlexChannel> list, long since)
    {
        var copies = Copies(store, list.Select(c => c.GuideId));
        var tested = store.Db.Query("SELECT channel_id,outcome FROM feed_quality WHERE tested_ms>=?", since).ToDictionary(r => (string)r["channel_id"]!, r => r["outcome"] as string, StringComparer.Ordinal);
        var outcomes = copies.Select(id => tested.GetValueOrDefault(id)).ToArray();
        var broken = list.Where(c => Copies(store, [c.GuideId]) is { Length: > 0 } own && own.Where(tested.ContainsKey).ToArray() is { Length: > 0 } seen
            && seen.Length == own.Length && seen.All(id => tested[id] == "bad")).Select(c => c.Name).ToArray();
        return (copies.Length, outcomes.Count(o => o == "good"), outcomes.Count(o => o == "bad"), broken);
    }

    // For the weekly Telegram note. Null when no scan ran in the last week.
    internal static string? Note(DvrStore store, IReadOnlyList<PlexChannel> list, DateTimeOffset utc)
    {
        var started = store.Db.Scalar<long?>("SELECT MAX(started_ms) FROM feed_scans");
        if (started is not { } since || utc.ToUnixTimeMilliseconds() - since > Week) return null;
        var (copies, good, bad, broken) = Count(store, list, since);
        if (good + bad == 0) return null;
        var text = $"Channel check: {good} of {good + bad} channel copies work well" + (good + bad < copies ? $" ({copies - good - bad} still to test)." : ".");
        if (broken.Length > 0) text += $" No working copy: {string.Join(", ", broken.Take(5))}" + (broken.Length > 5 ? $" and {broken.Length - 5} more." : ".");
        return text;
    }
}

internal sealed class FeedScanWorker(DvrStore store, IConfiguration config, StreamBoard streams, ProcessSupervisor supervisor, PlexChannels channels, ILogger<FeedScanWorker> logger) : BackgroundService
{
    private readonly bool enabled = config.GetValue("Dvr:WeeklyFeedScan", true);
    private readonly TimeZoneInfo zone = HomeTime.Zone;
    private const int AtOnce = 2;
    private const int MostTries = 3;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (enabled && FeedScan.Current(store) is null && FeedScan.Due(store, DateTimeOffset.UtcNow, zone)) FeedScan.Start(store, byHand: false);
                if (FeedScan.Current(store) is { } scan && MayRun(scan.ByHand)) await Work(scan.Id, scan.Started, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Weekly channel check paused {Type}", ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private bool MayRun(bool byHand) => byHand || enabled && FeedScan.Overnight(DateTimeOffset.UtcNow, zone);

    internal async Task Work(long scan, long started, CancellationToken ct)
    {
        var done = store.Db.Query("SELECT channel_id FROM feed_quality WHERE tested_ms>=?", started).Select(r => (string)r["channel_id"]!).ToHashSet(StringComparer.Ordinal);
        var left = new Queue<(string Id, int Tries)>(FeedScan.Copies(store, channels.List().Select(c => c.GuideId)).Where(id => !done.Contains(id)).Select(id => (id, 0)));
        var gate = new object();
        var stopped = false;
        async Task Lane()
        {
            while (!ct.IsCancellationRequested)
            {
                (string Id, int Tries) next;
                lock (gate)
                {
                    if (stopped || left.Count == 0) return;
                    if (FeedScan.Current(store) is not { } now || now.Id != scan || !MayRun(now.ByHand)) { stopped = true; return; }
                    next = left.Dequeue();
                }
                if (await Test(next.Id, ct)) continue;
                // Its stream was needed, or the provider was busy: come back to it a little later.
                lock (gate) if (next.Tries + 1 < MostTries) left.Enqueue((next.Id, next.Tries + 1));
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, AtOnce).Select(_ => Lane()));
        if (!stopped && !ct.IsCancellationRequested) { FeedScan.Finish(store, scan); logger.LogInformation("Weekly channel check finished"); }
    }

    private async Task<bool> Test(string channelId, CancellationToken ct)
    {
        StreamBoard.Slot? slot;
        // Leave one stream spare for someone who starts watching, and wait while the rest are needed.
        while ((slot = Take(channelId, ct)) is null)
        {
            if (FeedScan.Current(store) is not { } scan || !MayRun(scan.ByHand)) return false;
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        using (slot)
        {
            using var admission = store.Activity.TryEnter(out _);
            if (admission is null) return false;
            try
            {
                var result = await FeedTest.Run(store, config, supervisor, channelId, slot.Dispose, slot.Token, ct);
                if (result.Outcome == "unknown") return false;
                FeedQuality.Save(store, channelId, result.Picture, result.Outcome, result.Code, result.Waited);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        }
    }

    private StreamBoard.Slot? Take(string channelId, CancellationToken ct) => streams.TryCheck(Math.Max(1, IngestPolicy.Max - 1), ct, AtOnce, channelId);
}
