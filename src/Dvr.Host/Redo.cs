namespace Dvr.Host;

// When a recording failed, came out short or was the wrong show, books the next showing of the same episode or film.
// The poor copy is left alone; the owner decides what happens to it.
internal static class Redo
{
    internal const int Attempts = 3;
    private const long LookBack = 14L * 86_400_000;

    // job_id stays empty while there is no later showing to book.
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS redo_bookings(recording_id TEXT PRIMARY KEY,job_id TEXT UNIQUE,at_ms INTEGER NOT NULL);
        """);

    internal static IReadOnlyList<string> Wanting(DvrStore store, long now) => store.Db.Query($"""
        SELECT r.id FROM recordings r JOIN jobs j ON j.id=r.job_id JOIN programmes p ON p.id=j.programme_id
        LEFT JOIN recording_content_reviews v ON v.recording_id=r.id LEFT JOIN recording_checks k ON k.recording_id=r.id AND k.dismissed=0
        WHERE p.end_ms BETWEEN ? AND ? AND r.deletion_state='none' AND NOT EXISTS(SELECT 1 FROM redo_bookings b WHERE b.recording_id=r.id)
          AND NOT EXISTS(SELECT 1 FROM stopped_recordings x WHERE x.recording_id=r.id)
          AND (r.status='failed' OR j.state='missed' OR v.reason IN ('wrong-programme','known-provider-slate')
            OR (r.status IN ('partial','complete') AND v.reason IS NULL AND k.code IN ('{ShowCheck.Short}','{ShowCheck.OtherShow}','{ShowCheck.OtherSound}','{ShowCheck.Still}','{ShowCheck.Quiet}','{ShowCheck.WontPlay}')))
        ORDER BY p.end_ms DESC LIMIT 50
        """, now - LookBack, now).Select(r => (string)r["id"]!).ToArray();

    // The soonest showing on any station that is surely the same episode, or the same film. Null when none is listed yet.
    internal static string? Next(DvrStore store, string recordingId, long now)
    {
        var row = store.Db.Query("""
            SELECT p.title,p.category,p.airing_id,p.start_ms,p.end_ms,CASE WHEN p.identity='verified' THEN p.episode_key END AS episode_key,COALESCE(n.booked_number,n.number,a.season_number*1000+a.episode_number) AS number,a.guide_id
            FROM recordings r JOIN jobs j ON j.id=r.job_id JOIN programmes p ON p.id=j.programme_id
            LEFT JOIN guide_airings a ON a.id=p.airing_id LEFT JOIN series_airing_numbers n ON n.airing_id=p.airing_id WHERE r.id=?
            """, recordingId).SingleOrDefault();
        if (row is null) return null;
        var episode = row["episode_key"] as string;
        var number = row["number"];
        var film = row["category"] is "movie" ? 1 : 0;
        // Without an episode only a sister station, hours apart, surely has the same one.
        if (episode is null && number is null && film == 0)
            return row["airing_id"] is string shown ? SisterStations.Later(store, shown, now + 300_000).FirstOrDefault(id => FeedCaptureHistory.Primary(store, id) is not null) : null;
        var length = (long)row["end_ms"]! - (long)row["start_ms"]!;
        object?[] match = [row["title"], episode, episode, number, film, length];
        // Already booked again, or already saved properly some other time: nothing to do.
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs j JOIN programmes q ON q.id=j.programme_id JOIN recordings r ON r.id=j.recording_id LEFT JOIN series_airing_numbers m ON m.airing_id=q.airing_id LEFT JOIN guide_airings h ON h.id=q.airing_id WHERE r.id<>? AND " +
            string.Format(ClashFixer.Same, "q", "COALESCE(m.booked_number,h.season_number*1000+h.episode_number)") + $"""
             AND (j.state IN ('scheduled','recording','finalizing') OR (r.status IN ('complete','partial') AND r.deletion_state='none'
               AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=r.id AND v.reason<>'reviewed-ok')
               AND EXISTS(SELECT 1 FROM recording_checks k WHERE k.recording_id=r.id AND (k.code IS NULL OR k.dismissed=1)))))
            """, [recordingId, .. match]) == 1) return null;
        return store.Db.Query("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN sources s ON s.id=g.source_id AND s.enabled=1 AND s.catalog_generation=a.generation AND g.generation=a.generation LEFT JOIN series_airing_numbers n ON n.airing_id=a.id WHERE a.current=1 AND a.start_ms>? AND a.id IS NOT ? AND " +
            string.Format(ClashFixer.Same, "a", "COALESCE(n.number,a.season_number*1000+a.episode_number)") + " AND NOT EXISTS(SELECT 1 FROM jobs j JOIN programmes q ON q.id=j.programme_id WHERE q.airing_id=a.id) ORDER BY a.start_ms,(a.guide_id IS ?) DESC,a.id LIMIT 12",
            [now + 300_000, row["airing_id"], .. match, row["guide_id"]])
            .Select(r => (string)r["id"]!).FirstOrDefault(id => FeedCaptureHistory.Primary(store, id) is not null);
    }

    // How many redos led to this recording. A show that keeps failing is not booked for ever.
    internal static int Tries(DvrStore store, string recordingId)
    {
        var tries = 0;
        for (string? at = recordingId; tries < Attempts; tries++)
            if ((at = store.Db.Scalar<string>("SELECT b.recording_id FROM redo_bookings b JOIN recordings r ON r.job_id=b.job_id WHERE r.id=?", at)) is null) break;
        return tries;
    }

    internal static async Task RunAsync(DvrStore store, RecordingReadinessService readiness, RecordingIntentService intents, long now, CancellationToken ct)
    {
        if (!Helpers.On(store, Helpers.Redo)) return;
        foreach (var id in Wanting(store, now))
        {
            ct.ThrowIfCancellationRequested();
            if (Tries(store, id) >= Attempts) { store.Db.Execute("INSERT OR IGNORE INTO redo_bookings(recording_id,at_ms) VALUES(?,?)", id, now); continue; }
            if (Next(store, id, now) is not { } airing) continue;
            var feed = (string)FeedCaptureHistory.Primary(store, airing)!["id"]!;
            var was = store.Db.Query("""
                SELECT p.start_ms-j.start_ms AS before,j.end_ms-p.end_ms AS after,
                  COALESCE((SELECT i.user_id FROM recording_intents i WHERE i.job_id=j.id AND i.user_id IN (SELECT id FROM users)),(SELECT id FROM users ORDER BY created_ms,id LIMIT 1)) AS owner
                FROM recordings r JOIN jobs j ON j.id=r.job_id JOIN programmes p ON p.id=j.programme_id WHERE r.id=?
                """, id).Single();
            if (was["owner"] is not string owner) return;
            int pre = (int)Math.Clamp((long)was["before"]! / 1000, 0, 3600), post = (int)Math.Clamp((long)was["after"]! / 1000, 0, 3600);
            RecordingReadinessDto review;
            try { review = readiness.Review(new RecordingReadinessRequest(airing, feed, pre, post, false, true, false), ct); }
            catch (RecordingReadinessException) { continue; }
            if (!review.ConfirmationAllowed || review.ActivationRequired || review.LateStart) continue;
            var key = Guid.NewGuid().ToString("D");
            await intents.CommitSubscriptionAsync(owner, new RecordingIntentRequest(key, airing, feed, review.CatalogueVersion, review.SettingsVersion,
                false, true, false, pre, post), () => Helpers.On(store, Helpers.Redo) && Next(store, id, now) == airing, ct);
            if (store.Db.Scalar<string>("SELECT job_id FROM recording_intents WHERE user_id=? AND client_key=? AND state='committed'", owner, key) is { } job)
                store.Db.Execute("INSERT OR IGNORE INTO redo_bookings(recording_id,job_id,at_ms) VALUES(?,?,?)", id, job, now);
        }
    }
}

// Everything that looks back at finished recordings: the station clocks, the right-show check and re-recording.
internal sealed class AfterRecordingWorker(DvrStore store, RecordingReadinessService readiness, RecordingIntentService intents, ProcessSupervisor supervisor, IConfiguration config,
    ILogger<AfterRecordingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Dvr:AfterRecordingSeconds", 180))));
        while (await timer.WaitForNextTickAsync(ct))
        {
            using var work = store.Activity.TryEnter(out _);
            if (work is null) continue;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await Step("station clocks", () => { ShowClock.Learn(store, now); ShowClock.Apply(store, now); return Task.CompletedTask; }, ct);
            await Step("recording check", () => { ShowCheck.Run(store, now, ct); return Task.CompletedTask; }, ct);
            await Step("play test", () => PlayTest.NextAsync(store, supervisor, config, now, ct), ct);
            await Step("re-recording", () => Redo.RunAsync(store, readiness, intents, now, ct), ct);
        }
    }

    // One helper in trouble must not stop the others.
    private async Task Step(string name, Func<Task> run, CancellationToken ct)
    {
        try { await run(); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { logger.LogWarning("The {Step} step did not finish ({Type})", name, ex.GetType().Name); }
    }
}
