using System.Net;

namespace Dvr.Host;

internal enum FeedProbeOutcome { Alive, Dead, Unknown }

internal sealed record FeedProbeResult(FeedProbeOutcome Outcome, string Code);

// Five minutes before a booking starts, open its feed briefly. If the feed is dead
// and a backup copy of the same station answers, the recorder starts on that copy.
internal static class PreRollFeedCheck
{
    internal static readonly TimeSpan Lead = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(8);

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS preroll_checks(
          job_id TEXT PRIMARY KEY, checked_ms INTEGER NOT NULL, channel_id TEXT NOT NULL,
          outcome TEXT NOT NULL, code TEXT NOT NULL, switched_channel_id TEXT);
        """);

    // Pure decision from what the first response looked like.
    // Unknown means "not evidence about this feed" (account-wide limits, redirects).
    internal static FeedProbeResult Classify(int status, string? mediaType, ReadOnlySpan<byte> firstBytes, bool slate)
    {
        if (status is 401 or 403) return new(FeedProbeOutcome.Unknown, "source-auth-rejected");
        if (status is 423 or 429 or 509) return new(FeedProbeOutcome.Unknown, "source-connection-limited");
        if (status is >= 300 and < 400) return new(FeedProbeOutcome.Unknown, "source-redirect");
        if (status >= 500) return new(FeedProbeOutcome.Dead, "source-transient-http");
        if (status is 404 or 410) return new(FeedProbeOutcome.Dead, "source-http-rejected");
        if (status is < 200 or >= 300) return new(FeedProbeOutcome.Unknown, "source-http-rejected");
        var type = mediaType?.ToLowerInvariant() ?? "";
        if (type.Contains("mpegurl") || type.Contains("html") || type.Contains("json")) return new(FeedProbeOutcome.Dead, "direct-mpegts-required");
        if (firstBytes.Length == 0) return new(FeedProbeOutcome.Dead, "source-empty");
        if (!RecorderService.LooksLikeTransportStream(firstBytes)) return new(FeedProbeOutcome.Dead, "direct-mpegts-signature-required");
        if (slate) return new(FeedProbeOutcome.Dead, KnownProviderSlate.Code);
        return new(FeedProbeOutcome.Alive, "feed-ok");
    }

    internal static async Task<FeedProbeResult> ProbeAsync(Uri uri, bool allowLoopback, CancellationToken ct, RedirectRules? redirects = null, FeedSample? sample = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ProbeBudget);
        bool answered = false;
        redirects ??= new();
        var visited = new HashSet<Uri>();
        try
        {
          // Follow the same redirects a recording would, or a provider that redirects could never be checked.
          while (visited.Count <= RedirectRules.MaximumHops && visited.Add(uri))
          {
            using var client = await SafeHttp.CreateAsync(uri, allowLoopback, Timeout.InfiniteTimeSpan, budget.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (redirects.Next(uri, response, allowLoopback) is { } next) { uri = next; continue; }
            if (!response.IsSuccessStatusCode)
                return Classify((int)response.StatusCode, null, ReadOnlySpan<byte>.Empty, false);
            await using var body = await response.Content.ReadAsStreamAsync(budget.Token);
            // Read enough for the slate detector's window as well as the sync bytes.
            var buffer = new byte[16 * 1024 + 376];
            var length = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, budget.Token);
            var slate = new KnownProviderSlate().Observe(buffer.AsSpan(0, length));
            var result = Classify((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, buffer.AsSpan(0, length), slate);
            if (sample is null || result.Outcome != FeedProbeOutcome.Alive) return result;
            answered = true;
            budget.CancelAfter(TimeSpan.FromSeconds(sample.Seconds + 10));
            await sample.Read(body, buffer.AsMemory(0, length), budget.Token);
            return result;
          }
          return new(FeedProbeOutcome.Unknown, "source-redirect");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return answered ? new(FeedProbeOutcome.Alive, "feed-ok") : new(FeedProbeOutcome.Dead, "source-precheck-timeout"); }
        catch (HttpRequestException) { return new(FeedProbeOutcome.Dead, "source-connection-failed"); }
        catch (IOException) { return new(FeedProbeOutcome.Dead, "source-connection-failed"); }
        catch (System.Net.Sockets.SocketException) { return new(FeedProbeOutcome.Dead, "source-connection-failed"); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("source-", StringComparison.Ordinal))
        { return new(FeedProbeOutcome.Unknown, ex.Message); }
    }

    // Checks one feed. Any problem reading its address is a result for that feed, not the end of the whole
    // pass. Only our own short codes are kept, never raw error text.
    internal static async Task<FeedProbeResult> CheckAsync(DvrStore store, string channelId, string? programmeId, bool allowLoopback, CancellationToken ct, IConfiguration? config = null, FeedSample? sample = null)
    {
        try
        {
            var uri = Dvr.Core.InputPolicy.ParseSourceUrl(await store.SnapshotChannelStreamAsync(channelId, ct, programmeId), allowLoopback);
            return await ProbeAsync(uri, allowLoopback, ct, Redirects(store, config, channelId), sample);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(FeedProbeOutcome.Unknown, ex is InvalidOperationException or ArgumentException && ex.Message.Length <= 64 &&
                ex.Message.All(c => char.IsAsciiLetterLower(c) || c == '-') ? ex.Message : "source-unreadable");
        }
    }

    internal static RedirectRules? Redirects(DvrStore store, IConfiguration? config, string channelId) => config is null ? null :
        RedirectRules.For(config, store.Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?", channelId));

    internal static IReadOnlyList<IReadOnlyDictionary<string, object?>> Due(DvrStore store, long nowMs) => store.Db.Query("""
        SELECT j.id,j.channel_id,j.programme_id,j.start_ms FROM jobs j
        WHERE j.state='scheduled' AND j.programme_id IS NOT NULL AND j.start_ms>? AND j.start_ms<=?
          AND NOT EXISTS(SELECT 1 FROM preroll_checks k WHERE k.job_id=j.id)
        ORDER BY j.start_ms,j.id LIMIT 8
        """, nowMs + (long)MinimumHeadroom.TotalMilliseconds, nowMs + (long)Lead.TotalMilliseconds);

    // Skip bookings about to start so a probe never overlaps the recorder's own connect.
    internal static readonly TimeSpan MinimumHeadroom = TimeSpan.FromSeconds(30);

    internal static void Save(DvrStore store, string jobId, string channelId, FeedProbeResult result, string? switchedTo) =>
        store.Db.Execute("""
            INSERT INTO preroll_checks(job_id,checked_ms,channel_id,outcome,code,switched_channel_id) VALUES(?,?,?,?,?,?)
            ON CONFLICT(job_id) DO UPDATE SET checked_ms=excluded.checked_ms,outcome=excluded.outcome,code=excluded.code,
              switched_channel_id=excluded.switched_channel_id
            """, jobId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), channelId,
            result.Outcome.ToString().ToLowerInvariant(), result.Code, switchedTo);

    // A copy of the booked station that is clearly better than the booked one: a better picture that has really been
    // measured, or simply reliable when the booked one isn't. Null when the owner made the booked copy the main one.
    internal static string? BetterCopy(DvrStore store, string programmeId, string channelId)
    {
        if (store.CurrentAiring(programmeId, channelId) is not { } airing) return null;
        var copies = FeedCaptureHistory.Candidates(store, airing, channelId, booked: true).Select(c => c.Id).Append(channelId).ToArray();
        if (copies.Length < 2) return null;
        var ranks = store.Db.Query($"""
            WITH station AS (SELECT id FROM channels WHERE id IN ({string.Join(',', copies.Select(_ => "?"))})) {FeedCaptureHistory.History}
            SELECT c.id,q.height,{FeedQuality.Tier} AS tier,{FeedQuality.Trouble} AS trouble,
              EXISTS(SELECT 1 FROM guide_feed_preferences p WHERE p.channel_id=c.id) AS pinned
            FROM station s JOIN channels c ON c.id=s.id LEFT JOIN history h ON h.channel_id=c.id {FeedQuality.Join}
            """, [.. copies, DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds()]).ToDictionary(r => (string)r["id"]!, StringComparer.Ordinal);
        if (!ranks.TryGetValue(channelId, out var booked) || (long)booked["pinned"]! == 1) return null;
        long Trouble(string id) => ranks.TryGetValue(id, out var row) ? (long)row["trouble"]! : 0;
        return copies[..^1].FirstOrDefault(id => ranks.TryGetValue(id, out var row) &&
            (Trouble(id) < Trouble(channelId) || Trouble(id) == 0 && row["height"] is long && Convert.ToDouble(row["tier"]) >= Convert.ToDouble(booked["tier"]) + 0.75));
    }

    // The backup copy the recorder should open first, if the pre-roll check chose one.
    internal static string? SwitchedChannel(DvrStore store, string jobId) =>
        store.Db.Scalar<string>("SELECT switched_channel_id FROM preroll_checks WHERE job_id=?", jobId);
}

internal sealed class PreRollFeedCheckWorker(DvrStore store, IConfiguration config, StreamBoard streams, ProcessSupervisor supervisor, ILogger<PreRollFeedCheckWorker> logger) : BackgroundService
{
    private readonly bool allowLoopback = bool.TryParse(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"), out var test) && test;
    private readonly bool fallback = config.GetValue("Dvr:AutomaticFeedFallback", true);
    private readonly bool enabled = config.GetValue("Dvr:PreRollFeedCheck", true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnce(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Pre-roll feed check failed {Type}", ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    internal async Task RunOnce(CancellationToken ct)
    {
        foreach (var job in PreRollFeedCheck.Due(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
        {
            // Earlier checks in this pass took time; this booking may be about to start by now.
            if ((long)job["start_ms"]! <= (DateTimeOffset.UtcNow + PreRollFeedCheck.MinimumHeadroom).ToUnixTimeMilliseconds()) continue;
            using var admission = store.Activity.TryEnter(out _);
            if (admission is null) return;
            // A check uses one provider connection; never take one a recording or viewer needs.
            var channelId = (string)job["channel_id"]!;
            using var slot = streams.TryCheck(IngestPolicy.Max, ct, channelId: channelId);
            if (slot is null) return;
            var jobId = (string)job["id"]!; var programmeId = (string)job["programme_id"]!;
            FeedProbeResult result;
            string? switchedTo = null;
            var sample = new FeedSample(3, 12 * 1024 * 1024);
            try
            {
                // A copy with a better picture, or one that hasn't been letting us down, may be known by now.
                if (fallback && PreRollFeedCheck.BetterCopy(store, programmeId, channelId) is { } better &&
                    (await PreRollFeedCheck.CheckAsync(store, better, null, allowLoopback, slot.Token, config)).Outcome == FeedProbeOutcome.Alive) switchedTo = better;
                result = await PreRollFeedCheck.CheckAsync(store, channelId, programmeId, allowLoopback, slot.Token, config, sample);
                if (switchedTo is null && result.Outcome == FeedProbeOutcome.Dead && fallback)
                    switchedTo = await FindWorkingBackup(programmeId, channelId, slot.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; } // a recording or viewer needed the stream
            slot.Dispose();
            if (result.Outcome == FeedProbeOutcome.Alive)
                FeedQuality.Save(store, channelId, await FeedQuality.Measure(sample.Data, config, supervisor, full: false, ct));
            PreRollFeedCheck.Save(store, jobId, channelId, result, switchedTo);
            logger.LogInformation("Pre-roll check for job {JobId}: {Outcome} {Code}{Switch}", jobId, result.Outcome, result.Code,
                switchedTo is null ? "" : ", starting on a backup copy");
        }
    }

    private async Task<string?> FindWorkingBackup(string programmeId, string channelId, CancellationToken ct)
    {
        var airing = store.CurrentAiring(programmeId, channelId);
        if (airing is null) return null;
        var plan = FeedCaptureHistory.Candidates(store, airing, channelId, booked: true);
        var tried = new HashSet<string>(StringComparer.Ordinal) { channelId };
        var triedUrls = new HashSet<Uri>();
        while (tried.Count <= FeedCaptureHistory.MaximumBackups)
        {
            var alternate = await store.SnapshotAlternateStreamAsync(programmeId, channelId, plan, tried, triedUrls, ct);
            if (alternate is not { } next) return null;
            tried.Add(next.ChannelId);
            Uri uri;
            try { uri = Dvr.Core.InputPolicy.ParseSourceUrl(next.StreamUrl, allowLoopback); }
            catch (ArgumentException) { continue; }
            triedUrls.Add(uri);
            if ((await PreRollFeedCheck.ProbeAsync(uri, allowLoopback, ct, PreRollFeedCheck.Redirects(store, config, next.ChannelId))).Outcome == FeedProbeOutcome.Alive) return next.ChannelId;
        }
        return null;
    }
}
