using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dvr.Core;

namespace Dvr.Host;

internal sealed partial class RecorderService(DvrStore store, StorageGate storage, ProcessSupervisor supervisor, IConfiguration config, ILogger<RecorderService> logger, TerminalQuiescence? terminal = null, StreamBoard? streams = null) : BackgroundService
{
    private readonly SemaphoreSlim ingest = new(IngestPolicy.Max, IngestPolicy.Max);
    // Captures running beside the dispatcher when more than one ingest slot is configured.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> running = new(StringComparer.Ordinal);
    // Bookings that couldn't start or broke down, and when they are tried again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long At, int Tries)> waiting = new(StringComparer.Ordinal);
    private long nextFence = store.Db.Scalar<long>("SELECT COALESCE(MAX(fence),0)+1 FROM ingest_leases");
    private readonly string ffmpeg = Path.GetFullPath(config["Dvr:FfmpegPath"] ?? throw new InvalidOperationException("ffmpeg-not-configured"));
    private readonly string ffprobe = Path.GetFullPath(config["Dvr:FfprobePath"] ?? throw new InvalidOperationException("ffprobe-not-configured"));
    private readonly bool allowLoopback = bool.TryParse(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"), out var test) && test;
    private readonly int testFinalizationDelayMs = string.Equals(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"),"true",StringComparison.OrdinalIgnoreCase)?Math.Clamp(config.GetValue("Dvr:TestFinalizationDelayMs",0),0,10000):0;
    private readonly bool testForceProbeFailure = string.Equals(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"),"true",StringComparison.OrdinalIgnoreCase)&&config.GetValue("Dvr:TestForceProbeFailure",false);
    private readonly bool testCrashAfterFinalOutput = string.Equals(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"),"true",StringComparison.OrdinalIgnoreCase)&&config.GetValue("Dvr:TestCrashAfterFinalOutputCreated",false);
    private readonly bool testCrashAfterJournalPublication = string.Equals(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"),"true",StringComparison.OrdinalIgnoreCase)&&config.GetValue("Dvr:TestCrashAfterJournalPublication",false);
    private static readonly TimeSpan NoProgressTimeout = TimeSpan.FromSeconds(20);
    // Prefer the next capture when assembly would start close to a booking.
    private static readonly TimeSpan FinalizationHandoffWindow = TimeSpan.FromMinutes(3);
    internal sealed class RemuxProgress
    {
        private long highWaterBytes;
        private TimeSpan lastGrowth;

        internal bool Expired(TimeSpan elapsed, long outputBytes)
        {
            if (outputBytes > highWaterBytes) { highWaterBytes = outputBytes; lastGrowth = elapsed; }
            return elapsed - lastGrowth >= TimeSpan.FromMinutes(2) || elapsed >= TimeSpan.FromHours(1);
        }
    }
    private readonly TimeSpan pictureCheckEvery = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Dvr:PictureCheckSeconds", 20), 0, 300));
    private readonly TimeSpan noVideoAfter = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Dvr:NoVideoSeconds", 40), 5, 300));
    private readonly double providerWaitSeconds = Math.Clamp(config.GetValue("Dvr:ProviderWaitSeconds", 30.0), 1, 300);
    private readonly bool automaticFeedFallback = config.GetValue("Dvr:AutomaticFeedFallback", true);
    private static readonly TimeSpan FeedPrecheckBudget = TimeSpan.FromSeconds(8);
    private const int MaximumAttemptsPerFeed = 7;
    private const int MaximumRedirectHops = 3;
    private readonly string? httpRedirectSourceId = config["Dvr:ProviderHttpRedirectSourceId"];
    private readonly HashSet<string> httpRedirectHosts = new(
        (config["Dvr:ProviderHttpRedirectHosts"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        StringComparer.OrdinalIgnoreCase);
    private readonly IPNetwork? httpRedirectNetwork = ReadProviderRedirectNetwork(config["Dvr:ProviderHttpRedirectNetwork"]);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            stoppingToken.ThrowIfCancellationRequested();
            using var admission = store.Activity.TryEnter(out _);
            if (admission is not null)
            {
                await ReconcileInterrupted(stoppingToken);
                stoppingToken.ThrowIfCancellationRequested();
                terminal?.MarkStartupComplete();
                break;
            }
            await Task.Delay(1000, stoppingToken);
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            Heartbeat.Beat();
            try { OwnBackups.LookThrough(store); if (!await DispatchOne(stoppingToken)) await Task.Delay(1000, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError("Recorder dispatcher error {Code}", RedactedCode(ex)); try { await Task.Delay(2000, stoppingToken); } catch (OperationCanceledException) { } }
        }
        try { await Task.WhenAll(running.Values); } catch { }
    }

    private async Task<bool> DispatchOne(CancellationToken ct)
    {
        using var admission = store.Activity.TryEnter(out _);
        if (admission is null) return false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        MarkMissedJobs(now);
        var row = store.Db.Query("""
            SELECT j.*, COALESCE(p.start_ms, j.start_ms) AS airing_start_ms
            FROM jobs j LEFT JOIN programmes p ON p.id=j.programme_id
            WHERE j.state='scheduled' AND j.start_ms<=? AND j.end_ms>?
            ORDER BY j.start_ms,j.created_ms LIMIT ?
            """, now, now, IngestPolicy.Max + 1 + waiting.Count).FirstOrDefault(job => !running.ContainsKey((string)job["id"]!) && !(waiting.TryGetValue((string)job["id"]!, out var later) && later.At > now));
        if (row is null) return running.IsEmpty && await TryFinalizeDeferred(ct);
        if (IngestPolicy.Max > 1) return StartConcurrent(row, ct);
        if (!storage.CheckCapture((string)row["recording_id"]!, 1024 * 1024).Allowed || !await ingest.WaitAsync(0, ct)) return false;
        try
        {
            if (!OpenStream(row)) return false;
            using var working = Heartbeat.Long();
            try { await Capture(row, ct); }
            finally { streams?.CloseRecording((string)row["id"]!); }
        }
        finally { ingest.Release(); }
        return true;
    }

    // Every provider connection is counted on one board. False when none is spare yet.
    private bool OpenStream(IReadOnlyDictionary<string, object?> job) =>
        streams is null || streams.OpenRecording((string)job["id"]!, (string)job["channel_id"]!, (string)job["title"]!) is not null;

    private bool StartConcurrent(IReadOnlyDictionary<string, object?> row, CancellationToken ct)
    {
        var jobId = (string)row["id"]!;
        if (!storage.CheckCapture((string)row["recording_id"]!, 1024 * 1024).Allowed || !ingest.Wait(0)) return false;
        // The capture outlives this dispatch pass, so it holds its own activity admission.
        var held = store.Activity.TryEnter(out _);
        if (held is null || !OpenStream(row))
        {
            held?.Dispose();
            ingest.Release();
            return false;
        }
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        running[jobId] = Task.Run(async () =>
        {
            await started.Task;
            try { await Capture(row, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogError("Recorder capture error {Code}", RedactedCode(ex)); }
            finally
            {
                streams?.CloseRecording(jobId);
                held.Dispose();
                ingest.Release();
                running.TryRemove(jobId, out _);
            }
        });
        started.SetResult();
        return true;
    }

    private bool HasUpcomingCapture(DateTimeOffset until) => store.Db.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM jobs WHERE state='scheduled' AND start_ms<? AND end_ms>?)
        """, until.ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) == 1;

    private void MarkMissedJobs(long now)
    {
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs WHERE state='scheduled' AND end_ms<=?)", now) == 0)
            return;

        store.Db.Transaction(() =>
        {
            // One that was to go on but never got the chance: what it has so far is put together later.
            foreach (var job in store.Db.Query("SELECT j.id,j.recording_id FROM jobs j JOIN recordings r ON r.id=j.recording_id WHERE j.state='scheduled' AND j.end_ms<=? AND r.has_media=1", now))
            {
                store.Db.Execute("UPDATE recordings SET status='partial',finished_ms=COALESCE(finished_ms,?),coverage_uncertain=1,version=version+1 WHERE id=?", now, job["recording_id"]);
                store.Db.Execute("UPDATE jobs SET state='partial',reason='adjacent-recording-segment-playback',version=version+1 WHERE id=?", job["id"]);
            }
            store.Db.Execute("""
                UPDATE recordings SET status='failed',finished_ms=?,version=version+1
                WHERE has_media=0 AND finished_ms IS NULL AND job_id IN
                    (SELECT id FROM jobs WHERE state='scheduled' AND end_ms<=?)
                """, now, now);
            store.Db.Execute("""
                UPDATE jobs SET state='missed',reason='airing-ended-before-start',version=version+1
                WHERE state='scheduled' AND end_ms<=?
                """, now);
        });
    }

    private async Task Capture(IReadOnlyDictionary<string, object?> job, CancellationToken appCt)
    {
        var jobId = (string)job["id"]!; var recordingId = (string)job["recording_id"]!; var channelId = (string)job["channel_id"]!;
        using var end = new RecordingEnd(store.Db, jobId, (long)job["end_ms"]!); string? leaseId = null; var locallyClosed = true; var reachedEnd = false; var gaps = 0;
        var airingStart = DateTimeOffset.FromUnixTimeMilliseconds((long)job["airing_start_ms"]!);
        var writeBudget = storage.CreateCaptureWriteBudget(recordingId);
        var sawMedia = false;
        // After a breakdown the gap it left is still open.
        string? hole = store.Db.Scalar<string>("SELECT id FROM gaps WHERE recording_id=? AND cause='recorder-error' AND end_ms=start_ms ORDER BY start_ms DESC LIMIT 1", recordingId); // the gap still being filled: one interruption is one gap, however many tries it takes
        void NoteMedia(DateTimeOffset firstPacketAt)
        {
            waiting.TryRemove(jobId, out _);
            if (hole is not null) store.Db.Execute("UPDATE gaps SET end_ms=MAX(start_ms,?) WHERE id=?", firstPacketAt.ToUnixTimeMilliseconds(), hole);
            if (sawMedia) return;
            sawMedia = true;
            if (!CaptureStartGrace.IsLateStart(firstPacketAt, airingStart)) return;

            store.Db.Transaction(() =>
            {
                store.Db.Execute("UPDATE recordings SET coverage_uncertain=1,version=version+1 WHERE id=?", recordingId);
                store.Db.Execute("UPDATE jobs SET reason='late-start',version=version+1 WHERE id=? AND reason IS NULL", jobId);
            });
        }

        try
        {
            string address;
            try { address = await store.SnapshotChannelStreamAsync(channelId,appCt,job["programme_id"] as string); }
            catch (Exception ex) when (BookedChannel.Refused(ex) && job["programme_id"] is string)
            {
                var moved = BookedChannel.Move(store, jobId);
                if (moved)
                {
                    var now = store.Db.Query("SELECT channel_id,programme_id FROM jobs WHERE id=?", jobId).Single();
                    job = new Dictionary<string, object?>(job) { ["channel_id"] = now["channel_id"], ["programme_id"] = now["programme_id"] };
                    channelId = (string)now["channel_id"]!;
                }
                logger.LogWarning("Recording {RecordingId}: the booked channel is refused, {Code}; trying {What}", recordingId, RedactedCode(ex), moved ? "another copy" : "its last known link");
                address = await store.SnapshotChannelStreamAsync(channelId, appCt, (string)job["programme_id"]!, lastKnown: !moved);
            }
            var uri = InputPolicy.ParseSourceUrl(address, allowLoopback);
            leaseId = Guid.NewGuid().ToString("N"); var fence = Interlocked.Increment(ref nextFence) - 1; var acquired = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            store.Db.Transaction(() =>
            {
                if (!storage.CheckCapture(recordingId, 1024 * 1024).Allowed) throw new InvalidOperationException("storage-admission-blocked");
                store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms,owner_pid,owner_started_ms) VALUES(?,?,?,'active',?,?,?)", leaseId, jobId, fence, acquired, Environment.ProcessId, new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime()).ToUnixTimeMilliseconds());
                if (store.Db.Execute("UPDATE jobs SET state='recording',version=version+1 WHERE id=? AND state='scheduled'", jobId) != 1) throw new InvalidOperationException("job-admission-race");
                store.Db.Execute("UPDATE recordings SET status='growing',started_ms=COALESCE(started_ms,?),version=version+1 WHERE id=?", acquired, recordingId);
            });
            var working = Path.Combine(CaptureSpool.Root(store, recordingId), ".working", recordingId); Directory.CreateDirectory(working);
            var attemptedChannels = new HashSet<string>(StringComparer.Ordinal) { channelId };
            var activeChannel = channelId;
            var bookedAiring = job["programme_id"] is string bookedProgramme ? store.CurrentAiring(bookedProgramme,channelId) : null;
            var backupPlan = automaticFeedFallback && bookedAiring is not null
                ? FeedCaptureHistory.Candidates(store,bookedAiring,channelId,booked:true) : Array.Empty<BackupFeed>();
            var feedEntryUri = uri;
            var refreshedDelivery = false;
            var attemptedUris = new HashSet<Uri> { uri };
            var attemptedFeedUrls = new HashSet<Uri> { uri };
            var isHttpRedirectSource = httpRedirectSourceId is not null &&
                httpRedirectSourceId == store.Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?", channelId);
            var approvedHttpHosts = isHttpRedirectSource ? httpRedirectHosts : null;
            var approvedHttpNetwork = isHttpRedirectSource ? httpRedirectNetwork : null;
            var priorFeedRedirected = false;
            var redirectHops = 0;
            var sourceFailures = 0;
            var nextEpochReason = "producer-start";
            // The pre-roll check found the booked feed dead and a backup copy answering: start there.
            if (backupPlan.Count > 0 && job["programme_id"] is string checkedProgramme &&
                PreRollFeedCheck.SwitchedChannel(store, jobId) is { } preferred &&
                await store.SnapshotAlternateStreamAsync(checkedProgramme, channelId, backupPlan.Where(feed => feed.Id == preferred).ToArray(),
                    attemptedChannels, attemptedFeedUrls, appCt) is { } early)
            {
                uri = InputPolicy.ParseSourceUrl(early.StreamUrl, allowLoopback);
                feedEntryUri = uri;
                activeChannel = early.ChannelId;
                // The booked feed wasn't opened, so it stays available if the backup copies fail.
                attemptedChannels.Clear();
                attemptedChannels.Add(activeChannel);
                attemptedFeedUrls.Clear();
                attemptedFeedUrls.Add(uri);
                attemptedUris.Clear();
                attemptedUris.Add(uri);
                nextEpochReason = "preroll-switch";
                logger.LogInformation("Recording {RecordingId} starts on a backup copy chosen by the pre-roll check", recordingId);
            }
            var attempt = 0;
            var pictureSwitches = 0;
            var pictureReopens = 0;
            var reopenedAt = DateTimeOffset.MinValue;
            var refusals = 0;
            // The backup provider's copies of this station, looked up when the main provider first fails for good.
            Queue<Uri>? spares = null;
            var onBackup = false;
            var bookedUri = uri;
            var dry = 0; // tries in a row that brought next to nothing
            async Task<bool> ToBackupProvider(string code)
            {
                if (streams?.Recording(jobId) is not { } slot || end - DateTimeOffset.UtcNow < TimeSpan.FromSeconds(3)) return false;
                try { spares ??= new(BackupProvider.Copies(store, channelId, allowLoopback)); }
                catch (Exception ex) when (ex is not (OperationCanceledException or NativeSqliteException)) { spares = new(); logger.LogWarning("Backup provider list could not be read {Type}", ex.GetType().Name); }
                if (spares.Count == 0 || !streams.ToBackup(slot, BackupProvider.Streams(store))) return false;
                uri = feedEntryUri = spares.Dequeue();
                onBackup = true;
                refreshedDelivery = false; priorFeedRedirected = true;
                attempt = 0; redirectHops = 0; sourceFailures = 0; refusals = 0; dry = 0;
                attemptedUris.Clear(); attemptedUris.Add(uri);
                nextEpochReason = "backup-provider";
                BackupProvider.Used(store);
                logger.LogInformation("Recording {RecordingId} moves to the backup provider after {Code}", recordingId, code);
                await end.Wait(TimeSpan.FromSeconds(1), appCt);
                return true;
            }
            // Without a moving picture or sound: worth leaving this feed for the backup provider, or opening it once more.
            // Every further try comes later than the last, because some shows are meant to be still.
            bool WorthTrying()
            {
                if (!onBackup && pictureSwitches < PictureWatch.MostSwitches && streams?.Recording(jobId) is not null)
                {
                    try { spares ??= new(BackupProvider.Copies(store, channelId, allowLoopback)); }
                    catch (Exception ex) when (ex is not (OperationCanceledException or NativeSqliteException)) { spares = new(); }
                    if (spares.Count > 0) return true;
                }
                return pictureReopens < PictureWatch.MostReopens && DateTimeOffset.UtcNow - reopenedAt >= pictureCheckEvery * 6 * pictureReopens;
            }
            // A stretch without a picture or sound is as good as missing. What goes on after a reconnect is still the same stretch.
            string NoteBad(PictureWatch.BadSpell spell) => store.Db.Transaction(() =>
            {
                var (from, to) = (spell.From.ToUnixTimeMilliseconds(), Math.Max(spell.From.ToUnixTimeMilliseconds(), spell.To.ToUnixTimeMilliseconds()));
                if (store.Db.Scalar<string>("SELECT id FROM gaps WHERE recording_id=? AND cause=? AND end_ms>=? ORDER BY end_ms DESC LIMIT 1", recordingId, spell.Code, from - 15_000) is { } same)
                {
                    store.Db.Execute("UPDATE gaps SET end_ms=MAX(end_ms,?) WHERE id=?", to, same);
                    return same;
                }
                gaps++;
                var id = Guid.NewGuid().ToString("N");
                store.Db.Execute("INSERT INTO gaps(id,recording_id,start_ms,end_ms,precision,cause) VALUES(?,?,?,?,'estimated',?)", id, recordingId, from, to, spell.Code);
                store.Db.Execute("UPDATE recordings SET coverage_uncertain=1,gap_count=gap_count+1,version=version+1 WHERE id=?", recordingId);
                return id;
            });
            // The backup copies failed as well. Start over with the main provider, once it has a stream free.
            async Task<bool> ToMainProvider()
            {
                try { uri = InputPolicy.ParseSourceUrl(await store.SnapshotChannelStreamAsync(channelId, appCt, job["programme_id"] as string), allowLoopback); }
                catch (InvalidOperationException) { uri = bookedUri; } // the guide changed meanwhile; the recording goes on
                while (streams?.Recording(jobId) is { } slot && !streams.ToMain(slot))
                {
                    if (end - DateTimeOffset.UtcNow < TimeSpan.FromSeconds(3)) return false;
                    await end.Wait(TimeSpan.FromSeconds(1), appCt);
                }
                onBackup = false; spares = null; priorFeedRedirected = false; dry = 0;
                activeChannel = channelId;
                return true;
            }
            var stream = streams?.Recording(jobId);
            while (attempt < MaximumAttemptsPerFeed && DateTimeOffset.UtcNow < end && !appCt.IsCancellationRequested)
            {
                attempt++;
                var canRetryFeed = attempt < MaximumAttemptsPerFeed;
                var epochNumber=AllocateEpoch(recordingId,nextEpochReason,onBackup ? BackupProvider.Channel : activeChannel);var epoch = Path.Combine(working, $"epoch-{epochNumber:D6}"); Directory.CreateDirectory(epoch); var attemptStart = DateTimeOffset.UtcNow;
                if (!onBackup) stream?.Use(activeChannel);
                // A buffering feed is left only when a backup copy is ready to take over; otherwise some of it beats none.
                var copyLeft = !onBackup && automaticFeedFallback && job["programme_id"] is string &&
                    attemptedChannels.Count <= FeedCaptureHistory.MaximumBackups && backupPlan.Any(feed => !attemptedChannels.Contains(feed.Id));
                async Task<bool> BetterReady(string trouble) =>
                    copyLeft && (!PictureWatch.Is(trouble) || pictureSwitches < PictureWatch.MostSwitches) && await store.SnapshotAlternateStreamAsync((string)job["programme_id"]!, channelId, backupPlan,
                        attemptedChannels.ToHashSet(StringComparer.Ordinal), attemptedFeedUrls.ToHashSet(), appCt) is not null ||
                    PictureWatch.Is(trouble) && WorthTrying();
                var damage = new FeedDamage();
                var picture = pictureCheckEvery > TimeSpan.Zero ? new PictureWatch() : null;
                var result = await CaptureAttempt(uri, epoch, recordingId, epochNumber, leaseId, end, writeBudget, NoteMedia, appCt, stream, BetterReady, picture, damage);
                var attemptOver = DateTimeOffset.UtcNow < end ? DateTimeOffset.UtcNow : end;
                var bad = picture?.Spells(attemptOver) ?? [];
                PictureWatch.BadSpell? stillBad = picture?.Trouble is null ? null : bad[^1];
                locallyClosed = result.LocalClosed && store.Db.Scalar<string>("SELECT state FROM ingest_leases WHERE id=?", leaseId) != "lost";
                if (locallyClosed && !onBackup)
                {
                    try { FeedCaptureHistory.Observe(store,activeChannel,recordingId,epochNumber,result.Code,result.HttpStatus,result.RetryAfter,damage.Verdict ?? (bad.Count > 0 ? bad[^1].Code : null)); }
                    catch (NativeSqliteException) { logger.LogWarning("Could not save feed history for recording {RecordingId}",recordingId); }
                }
                foreach (var spell in bad) if (spell != stillBad || result.ReachedEnd) NoteBad(spell);
                if (!locallyClosed) { store.Db.Execute("UPDATE ingest_leases SET state='lost' WHERE id=?", leaseId); break; }
                if (result.ReachedEnd) { reachedEnd = true; break; }
                var refused = ProviderWatch.Refusal(result.Code);
                dry = store.Db.Scalar<double>("SELECT COALESCE(SUM(duration_seconds),0.0) FROM recording_segments WHERE recording_id=? AND epoch=?", recordingId, epochNumber) < 10 ? dry + 1 : 0;
                refusals = refused ? refusals + 1 : 0;
                if (refused && !onBackup)
                {
                    try { ProviderWatch.Note(store, activeChannel, result.Code); }
                    catch (NativeSqliteException) { logger.LogWarning("Could not save a provider refusal for recording {RecordingId}", recordingId); }
                    if (result.Code == ProviderWatch.Full) streams?.ProviderFull();
                }
                var switchDelay = TimeSpan.FromSeconds(1);
                var admission = "";
                var attemptWritten = store.Db.Scalar<double>("SELECT COALESCE(SUM(duration_seconds),0.0) FROM recording_segments WHERE recording_id=? AND epoch=?", recordingId, epochNumber);
                // A feed that recorded for a while has earned a fresh set of quick retries. After a long good stretch,
                // earlier trouble no longer counts against it or against the other copies.
                if (attemptWritten >= 60) { attempt = 1; canRetryFeed = true; }
                if (attemptWritten >= 600)
                {
                    sourceFailures = 0;
                    refreshedDelivery = false;
                    if (picture?.WasGood == true) pictureSwitches = pictureReopens = 0;
                    if (!onBackup)
                    {
                        attemptedChannels.Clear(); attemptedChannels.Add(activeChannel);
                        attemptedFeedUrls.Clear(); attemptedFeedUrls.Add(feedEntryUri);
                    }
                }
                var redirect = result.HttpStatus == 302 && canRetryFeed && redirectHops < MaximumRedirectHops
                    ? ResolveRedirect(uri, result.RedirectLocation, allowLoopback, out admission, onBackup ? null : approvedHttpHosts, onBackup ? null : approvedHttpNetwork)
                    : null;
                // The configured provider's delivery redirect keeps us on the selected station.
                var preferRedirect = (priorFeedRedirected || admission == "approved-provider-http") && redirect is not null &&
                    !attemptedUris.Contains(redirect) && !attemptedFeedUrls.Contains(redirect);
                var attemptEnded = DateTimeOffset.UtcNow;
                var redirectDelay = result.RetryAfter ?? TimeSpan.Zero;
                // Setup during pre-roll, including an admitted redirect, is not a programme gap; neither is a
                // connect failure before any media within the short startup grace.
                // If the next attempt delivers its first packet after the grace, it records that late start.
                if (CaptureStartGrace.IsSetupFailure(attemptEnded, airingStart, sawMedia)) sawMedia = false;
                else if (redirect is not null) { } // being sent on to the real address is not an interruption
                else if (stillBad is { } spell) hole = NoteBad(spell);
                else if (hole is not null && attemptWritten <= 0)
                    store.Db.Execute("UPDATE gaps SET end_ms=MAX(start_ms,?),cause=CASE WHEN ?='known-provider-slate' THEN ? ELSE cause END WHERE id=?",
                        attemptEnded.ToUnixTimeMilliseconds(), result.Code, result.Code, hole);
                else
                {
                    gaps++;
                    // The gap begins where this attempt's media stopped, not when the attempt started:
                    // an attempt that captured 15 minutes before the source closed lost only the reconnect.
                    var gapStart = attemptStart + TimeSpan.FromSeconds(Math.Max(0, attemptWritten));
                    if (gapStart > attemptEnded) gapStart = attemptEnded;
                    var gap = hole = Guid.NewGuid().ToString("N");
                    store.Db.Transaction(() =>
                    {
                        store.Db.Execute("INSERT INTO gaps(id,recording_id,start_ms,end_ms,precision,cause) VALUES(?,?,?,?,?,?)", gap, recordingId, gapStart.ToUnixTimeMilliseconds(), attemptEnded.ToUnixTimeMilliseconds(), "estimated", result.Code);
                        store.Db.Execute("UPDATE recordings SET coverage_uncertain=1,gap_count=gap_count+1,version=version+1 WHERE id=?", recordingId);
                    });
                }
                if (result.Code == StorageLimit)
                {
                    // Not the feed's fault, so stay with it. Room may come back: old recordings are cleaned up, the owner
                    // deletes something, or the drive could just not be read for a moment.
                    var pause = TimeSpan.FromSeconds(2);
                    while (DateTimeOffset.UtcNow + pause < end)
                    {
                        await end.Wait(pause, appCt);
                        if (storage.CheckCapture(recordingId, 64 * 1024 * 1024).Allowed) break;
                        pause = TimeSpan.FromSeconds(Math.Min(pause.TotalSeconds * 2, providerWaitSeconds));
                    }
                    if (DateTimeOffset.UtcNow + pause >= end) break;
                    uri = feedEntryUri; redirectHops = 0; attempt = 0;
                    attemptedUris.Clear(); attemptedUris.Add(uri);
                    nextEpochReason = "storage-wait";
                    logger.LogInformation("Recording {RecordingId} goes on: there is room again", recordingId);
                    continue;
                }
                if (redirect is null) sourceFailures++;
                // A delivery URL can expire or go offline independently of the playlist URL.
                // Ask this same feed for a fresh URL before considering any alternate station version.
                if (!refreshedDelivery && uri != feedEntryUri && redirect is null && canRetryFeed &&
                    ShouldRefreshDelivery(result) && DateTimeOffset.UtcNow + switchDelay < end)
                {
                    refreshedDelivery = true;
                    uri = feedEntryUri;
                    redirectHops = 0;
                    attemptedUris.Clear();
                    attemptedUris.Add(uri);
                    nextEpochReason = "refresh-delivery";
                    logger.LogInformation("Refreshing the selected feed for recording {RecordingId} after {Code}", recordingId, result.Code);
                    await end.Wait(switchDelay, appCt);
                    continue;
                }
                if (!onBackup && !preferRedirect && automaticFeedFallback && job["programme_id"] is string programmeId &&
                    attemptedChannels.Count <= FeedCaptureHistory.MaximumBackups && DateTimeOffset.UtcNow + switchDelay < end &&
                    // Refused twice may be this one feed; when it is the account, the other copies say no as well.
                    (!PictureWatch.Is(result.Code) || pictureSwitches < PictureWatch.MostSwitches) &&
                    (CanSwitchFeed(result.Code, result.Retryable, result.RetryAfter, sourceFailures, result.HttpStatus) || result.Code == ProviderWatch.Refused && refusals == 2) &&
                    await store.SnapshotAlternateStreamAsync(programmeId, channelId, backupPlan, attemptedChannels, attemptedFeedUrls, appCt) is { } alternate)
                {
                    priorFeedRedirected |= result.HttpStatus == 302;
                    uri = InputPolicy.ParseSourceUrl(alternate.StreamUrl, allowLoopback);
                    feedEntryUri = uri;
                    refreshedDelivery = false;
                    activeChannel = alternate.ChannelId;
                    attemptedChannels.Add(activeChannel);
                    attemptedFeedUrls.Add(uri);
                    attemptedUris.Clear();
                    attemptedUris.Add(uri);
                    attempt = 0;
                    redirectHops = 0;
                    nextEpochReason = "feed-fallback";
                    if (result.Code == FeedBuffering) stream?.Switched();
                    if (PictureWatch.Is(result.Code)) pictureSwitches++;
                    sourceFailures = 0;
                    logger.LogInformation("Switching recording {RecordingId} to an approved alternate feed after {Code}", recordingId, result.Code);
                    await end.Wait(switchDelay, appCt);
                    continue;
                }
                // With no other copy to take, the provider's own redirect is the only way in.
                if ((priorFeedRedirected || redirect is not null) && result.HttpStatus == 302 && canRetryFeed && redirectHops < MaximumRedirectHops)
                {
                    if (DateTimeOffset.UtcNow + redirectDelay >= end) break;
                    if (redirect is null || attemptedFeedUrls.Contains(redirect) || !attemptedUris.Add(redirect))
                    {
                        logger.LogWarning("Provider redirect refused for recording {RecordingId}: {Reason}",
                            recordingId, redirect is null ? admission : "redirect-loop");
                        break;
                    }
                    uri = redirect;
                    redirectHops++;
                    attempt--; // the hop limit already bounds these
                    nextEpochReason = "provider-redirect";
                    logger.LogInformation("Trying a provider redirect for recording {RecordingId}, hop {Hop}, {Admission}",
                        recordingId, redirectHops, admission);
                    if (redirectDelay > TimeSpan.Zero) await end.Wait(redirectDelay, appCt);
                    continue;
                }
                // The main provider had its chance: a backup account beats waiting. When that one fails too, it's back to the main.
                if ((refusals >= 2 || onBackup && refused || !refused && (!result.Retryable || !canRetryFeed || dry >= 3)) && await ToBackupProvider(result.Code)) continue;
                if (PictureWatch.Is(result.Code))
                {
                    if (!onBackup && pictureSwitches++ < PictureWatch.MostSwitches && await ToBackupProvider(result.Code)) continue;
                    pictureReopens++;
                    reopenedAt = DateTimeOffset.UtcNow;
                }
                if (onBackup && (refused || !result.Retryable || !canRetryFeed || dry >= 3))
                {
                    if (!await ToMainProvider()) break;
                    result = result with { Retryable = true };
                    canRetryFeed = false;
                    refused = false;
                    feedEntryUri = uri;
                }
                if (refused)
                {
                    // The account is full or refused, which often clears by itself. Ask again now and then until the show ends.
                    var left = end - DateTimeOffset.UtcNow;
                    if (left < TimeSpan.FromSeconds(5)) break;
                    var wait = ProviderWatch.Wait(refusals, result.RetryAfter, providerWaitSeconds);
                    if (wait > left / 2) wait = left / 2;
                    uri = feedEntryUri;
                    refreshedDelivery = false;
                    redirectHops = 0;
                    sourceFailures = 0;
                    attempt = 0;
                    attemptedUris.Clear();
                    attemptedUris.Add(uri);
                    nextEpochReason = "provider-wait";
                    logger.LogInformation("Recording {RecordingId} waits {Seconds:0} seconds after {Code}", recordingId, wait.TotalSeconds, result.Code);
                    await end.Wait(wait, appCt);
                    continue;
                }
                if (!result.Retryable && !MayComeBack(result)) break;
                if (!canRetryFeed || !result.Retryable)
                {
                    // The quick retries are spent but the airing is still on. Provider outages
                    // and unavailable cards are often brief, so keep the booking alive: wait,
                    // then start again from the selected feed's own entry URL with a fresh
                    // retry and backup budget instead of abandoning the rest of the programme.
                    var outageDelay = LongOutageDelay(providerWaitSeconds);
                    if (DateTimeOffset.UtcNow + outageDelay >= end) break;
                    uri = feedEntryUri;
                    refreshedDelivery = false;
                    redirectHops = 0;
                    sourceFailures = 0;
                    attempt = 0;
                    attemptedUris.Clear();
                    attemptedUris.Add(uri);
                    attemptedFeedUrls.Clear();
                    attemptedFeedUrls.Add(uri);
                    attemptedChannels.Clear();
                    attemptedChannels.Add(activeChannel);
                    nextEpochReason = "reconnect";
                    logger.LogInformation("Recording {RecordingId} is still unavailable after {Code}; retrying until the airing ends",
                        recordingId, result.Code);
                    await end.Wait(outageDelay, appCt);
                    continue;
                }
                // The address a redirect led to is often good for one use only: ask the feed itself for a new one.
                if (uri != feedEntryUri)
                {
                    uri = feedEntryUri;
                    redirectHops = 0;
                    attemptedUris.Clear();
                    attemptedUris.Add(uri);
                }
                nextEpochReason = "reconnect";
                var delay = result.RetryAfter ?? JitteredBackoff(attempt - 1); if (DateTimeOffset.UtcNow + delay >= end) break; await end.Wait(delay, appCt);
            }
            if (!locallyClosed) { store.Db.Execute("UPDATE jobs SET state='blocked',reason='worker-teardown-unverified',version=version+1 WHERE id=?", jobId); return; }
            stream?.Dispose(); // the provider is done with; finishing the file needs no stream
            store.Db.Transaction(()=>{store.Db.Execute("UPDATE jobs SET state='finalizing',version=version+1 WHERE id=?",jobId);store.Db.Execute("UPDATE recordings SET status='finalizing',capture_phase='finalizing',version=version+1 WHERE id=?",recordingId);});
            if (HasUpcomingCapture(DateTimeOffset.UtcNow + FinalizationHandoffWindow) &&
                store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM recording_segments WHERE recording_id=?)", recordingId) == 1)
            {
                Finish(jobId, recordingId, "partial", "adjacent-recording-segment-playback", true, null, null,
                    coverageUncertain: !reachedEnd);
            }
            else
            {
                if (testFinalizationDelayMs > 0) await Task.Delay(testFinalizationDelayMs, appCt);
                await FinalizeRecording(jobId, recordingId, (string)job["title"]!, gaps, reachedEnd, working, leaseId, appCt);
            }
            await ReleaseLease(leaseId, appCt);
        }
        catch (OperationCanceledException) when (appCt.IsCancellationRequested)
        {
            if(leaseId is not null){if(locallyClosed&&LeaseWorkerVerifiedClosed(leaseId))await ReleaseLease(leaseId,CancellationToken.None);else store.Db.Execute("UPDATE ingest_leases SET state='lost',worker_state='uncertain' WHERE id=? AND state<>'released'",leaseId);}
        }
        catch (Exception ex)
        {
            logger.LogError("Recording failed {Code}", RedactedCode(ex));if(ex is ProcessOwnershipUncertainException&&leaseId is not null){BlockForUncertainWorker(jobId,recordingId,leaseId);return;}if (leaseId is not null && locallyClosed&&LeaseWorkerVerifiedClosed(leaseId)) await ReleaseLease(leaseId, CancellationToken.None);else if(leaseId is not null)store.Db.Execute("UPDATE ingest_leases SET state='lost',worker_state='uncertain' WHERE id=? AND state<>'released'",leaseId);
            var hasMedia = store.Db.Scalar<long>("SELECT COUNT(*) FROM recording_segments WHERE recording_id=?", recordingId) > 0;
            if (locallyClosed && (leaseId is null || LeaseWorkerVerifiedClosed(leaseId)) && TryLater(jobId, recordingId, end, RedactedCode(ex), hasMedia)) return;
            store.Db.Execute("UPDATE recordings SET status=?,finished_ms=?,coverage_uncertain=1,has_media=?,version=version+1 WHERE id=?", hasMedia ? "partial" : "failed", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), hasMedia, recordingId);
            store.Db.Execute("UPDATE jobs SET state=?,reason=?,version=version+1 WHERE id=?", hasMedia ? "partial" : "failed", hasMedia && CaptureSpool.Find(store,recordingId) != null && ex is IOException ? "archive-finalization-pending" : RedactedCode(ex), jobId);
        }
    }

    // While the show is still on, a booking that was refused or broke down gets another chance. The guide or whatever
    // went wrong may be put right in the meantime.
    private bool TryLater(string jobId, string recordingId, DateTimeOffset end, string code, bool hasMedia)
    {
        var tries = waiting.TryGetValue(jobId, out var last) ? last.Tries : 0;
        var wait = TimeSpan.FromSeconds(providerWaitSeconds / 2 * (1 << Math.Min(tries, 3)));
        var now = DateTimeOffset.UtcNow;
        if (now + wait + TimeSpan.FromSeconds(5) >= end) return false;
        if (!store.Db.Transaction(() =>
        {
            // Not once the file is being made, nor for a channel that no longer exists.
            if (store.Db.Execute("""
                UPDATE jobs SET state='scheduled',reason=?,version=version+1 WHERE id=? AND state IN ('scheduled','recording')
                  AND EXISTS(SELECT 1 FROM channels c WHERE c.id=jobs.channel_id) AND NOT EXISTS(SELECT 1 FROM finalization_outputs f WHERE f.recording_id=jobs.recording_id)
                """, code, jobId) != 1) return false;
            if (!hasMedia) return true;
            store.Db.Execute("INSERT INTO gaps(id,recording_id,start_ms,end_ms,precision,cause) VALUES(?,?,?,?,'estimated','recorder-error')", Guid.NewGuid().ToString("N"), recordingId, now.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds());
            store.Db.Execute("UPDATE recordings SET coverage_uncertain=1,gap_count=gap_count+1,version=version+1 WHERE id=?", recordingId);
            return true;
        })) return false;
        waiting[jobId] = ((now + wait).ToUnixTimeMilliseconds(), tries + 1);
        logger.LogWarning("Recording {RecordingId} is tried again in {Seconds:0} seconds after {Code}", recordingId, wait.TotalSeconds, code);
        return true;
    }

    private int AllocateEpoch(string recordingId,string reason,string channelId) => store.Db.Transaction(() =>
    {
        var value=checked((int)store.Db.Scalar<long>("SELECT COALESCE(MAX(epoch),-1)+1 FROM recording_epochs WHERE recording_id=?",recordingId));
        store.Db.Execute("INSERT INTO recording_epochs(recording_id,epoch,directory_name,started_ms,reason,capture_channel_id) VALUES(?,?,?,?,?,?)",
            recordingId,value,$"epoch-{value:D6}",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),reason,channelId);
        return value;
    });

    private bool LeaseWorkerVerifiedClosed(string leaseId)=>store.Db.Scalar<string>("SELECT worker_state FROM ingest_leases WHERE id=?",leaseId) is "none" or "exited";

    private async Task ReleaseLease(string leaseId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); store.Db.Execute("UPDATE ingest_leases SET state='quarantine',local_closed_ms=? WHERE id=? AND state IN ('active','draining')", now, leaseId);
        await Task.Delay(TimeSpan.FromSeconds(1), ct); store.Db.Execute("UPDATE ingest_leases SET state='released',released_ms=? WHERE id=? AND state='quarantine'", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), leaseId);
    }
}
