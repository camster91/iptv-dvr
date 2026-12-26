namespace Dvr.Host;

// Learns how late each show tends to run. While a booking records, the guide may
// move that airing's end later (sports, live events). The first and latest listed
// end are kept, and the recording goes on for as much longer; when the recording is over, the difference is saved per show title.
// Future automatic recordings of that show add the learned time at the end.
internal static class SmartPadding
{
    internal const int MaximumSeconds = 3600;
    internal const int MinimumSamples = 2;
    internal static readonly TimeSpan Memory = TimeSpan.FromDays(180);

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS padding_watch(job_id TEXT PRIMARY KEY, title_fold TEXT NOT NULL, first_end_ms INTEGER NOT NULL,
          latest_end_ms INTEGER NOT NULL, updated_ms INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS padding_samples(job_id TEXT PRIMARY KEY, title_fold TEXT NOT NULL, overrun_seconds INTEGER NOT NULL,
          observed_ms INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS padding_samples_title ON padding_samples(title_fold,observed_ms DESC);
        """);

    // Latest end the guide lists for this booking's airing: same station, same title, start within 10 minutes.
    private const string ListedEnd = """
        SELECT MAX(a.end_ms) FROM jobs j JOIN programmes p ON p.id=j.programme_id
        JOIN channels c ON c.id=j.channel_id JOIN source_guides g ON g.source_id=c.source_id AND g.guide_key=c.guide_key
        JOIN guide_airings a ON a.guide_id=g.id AND a.current=1 AND dvr_fold(a.title)=dvr_fold(p.title)
          AND a.start_ms BETWEEN p.start_ms-600000 AND p.start_ms+600000
        WHERE j.id=?
        """;

    // One pass: note guide ends for running bookings; turn finished ones into samples.
    internal static void Observe(DvrStore store, long nowMs) => store.Db.Transaction(() =>
    {
        foreach (var job in store.Db.Query("""
            SELECT j.id,p.title,p.end_ms FROM jobs j JOIN programmes p ON p.id=j.programme_id
            WHERE j.state IN ('recording') OR (j.state='scheduled' AND j.start_ms<=?)
            """, nowMs))
        {
            var id = (string)job["id"]!;
            var listed = store.Db.Scalar<long?>(ListedEnd, id) ?? (long)job["end_ms"]!;
            var known = store.Db.Scalar<long?>("SELECT latest_end_ms FROM padding_watch WHERE job_id=?", id) ?? (long)job["end_ms"]!;
            if (listed > known) RecordingTimes.RunsLate(store.Db, id, listed - known, listed);
            store.Db.Execute("""
                INSERT INTO padding_watch(job_id,title_fold,first_end_ms,latest_end_ms,updated_ms) VALUES(?,?,?,?,?)
                ON CONFLICT(job_id) DO UPDATE SET latest_end_ms=MAX(latest_end_ms,excluded.latest_end_ms),updated_ms=excluded.updated_ms
                """, id, FindFold.Normalize((string)job["title"]!), Math.Min(listed, (long)job["end_ms"]!), listed, nowMs);
        }
        foreach (var done in store.Db.Query("""
            SELECT w.* FROM padding_watch w JOIN jobs j ON j.id=w.job_id WHERE j.state NOT IN ('scheduled','recording')
            """))
        {
            // Only finished captures teach anything; cancelled or failed ones are dropped.
            var state = store.Db.Scalar<string>("SELECT state FROM jobs WHERE id=?", done["job_id"]);
            if (state is "complete" or "partial" or "finalizing")
                store.Db.Execute("INSERT OR IGNORE INTO padding_samples(job_id,title_fold,overrun_seconds,observed_ms) VALUES(?,?,?,?)",
                    done["job_id"], done["title_fold"],
                    (int)Math.Clamp(((long)done["latest_end_ms"]! - (long)done["first_end_ms"]!) / 1000, 0, MaximumSeconds), nowMs);
            store.Db.Execute("DELETE FROM padding_watch WHERE job_id=?", done["job_id"]);
        }
        store.Db.Execute("DELETE FROM padding_samples WHERE observed_ms<?", nowMs - (long)Memory.TotalMilliseconds);
        return 0;
    });

    // Extra seconds to add at the end. Needs at least two past recordings; uses the
    // second-largest recent overrun so one freak game doesn't pad everything forever.
    internal static int Learned(IReadOnlyList<int> overruns)
    {
        if (overruns.Count < MinimumSamples) return 0;
        var sorted = overruns.OrderDescending().ToArray();
        var pick = sorted[Math.Min(1, sorted.Length - 1)];
        if (pick <= 0) return 0;
        var rounded = (int)Math.Ceiling(pick / 60.0) * 60 + 60;
        return Math.Min(rounded, MaximumSeconds);
    }

    internal static (int Seconds, int Samples, int Late) Suggest(DvrStore store, string title)
    {
        var overruns = store.Db.Query("SELECT overrun_seconds FROM padding_samples WHERE title_fold=? ORDER BY observed_ms DESC LIMIT 10",
            FindFold.Normalize(title)).Select(r => checked((int)(long)r["overrun_seconds"]!)).ToArray();
        return (Learned(overruns), overruns.Length, overruns.Count(x => x > 0));
    }
}

internal sealed class SmartPaddingWorker(DvrStore store, ILogger<SmartPaddingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        do
        {
            try { SmartPadding.Observe(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning("Smart padding pass failed {Type}", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
