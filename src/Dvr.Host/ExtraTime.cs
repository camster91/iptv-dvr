namespace Dvr.Host;

// How a show fits in between the others. Shorter lists the bookings that give up some of their extra time for it.
internal sealed record Room(string? Refused, long StartMs, long EndMs, IReadOnlyList<(string JobId, long StartMs, long EndMs)> Shorter);

// The minutes recorded before and after a show. They are a bonus: when two shows follow each other and there is no room for
// both with their extra time, the extra time goes and both shows are recorded.
internal static class ExtraTime
{
    internal const int MostMinutes = 60;
    internal const int DefaultBefore = 1, DefaultAfter = 3;

    internal static (int Before, int After) Seconds(DvrStore store) =>
        (60 * AppSettings.SavedNumber(store.StateRoot, "MinutesBefore"), 60 * AppSettings.SavedNumber(store.StateRoot, "MinutesAfter"));

    // Rules that still have the old default get the new one. What the owner chose for one show stays.
    internal static void DefaultChanged(DvrStore store, (int Before, int After) old, (int Before, int After) now) => store.Db.Execute("""
        UPDATE series_subscriptions SET pre_seconds=?,post_seconds=?,version=version+1 WHERE pre_seconds=? AND post_seconds=? AND (pre_seconds<>? OR post_seconds<>?)
        """, now.Before, now.After, old.Before, old.After, now.Before, now.After);

    internal static Room Fit(NativeSqlite db, string title, long startMs, long endMs, long showStartMs, long showEndMs, string? except = null)
    {
        var jobs = db.Query("""
            SELECT j.id,j.title,j.start_ms,j.end_ms,j.state,MAX(j.start_ms,COALESCE(p.start_ms,j.start_ms)) AS show_start,MIN(j.end_ms,COALESCE(p.end_ms,j.end_ms)) AS show_end
            FROM jobs j LEFT JOIN programmes p ON p.id=j.programme_id
            WHERE j.state IN ('scheduled','recording') AND j.start_ms<? AND j.end_ms>? AND j.id IS NOT ? ORDER BY j.start_ms,j.id
            """, endMs, startMs, except).Select(r => (Id: (string)r["id"]!, Title: (string)r["title"]!, Start: (long)r["start_ms"]!, End: (long)r["end_ms"]!,
                ShowStart: (long)r["show_start"]!, ShowEnd: (long)r["show_end"]!, Running: (string)r["state"]! == "recording")).ToArray();
        var shorter = new Dictionary<string, (string, long, long)>(StringComparer.Ordinal);
        string? Refused() => BookingLimits.Refused(title, startMs, jobs.Where(j => j.Start < endMs && j.End > startMs).Select(j => (j.Title, j.Start, j.End)));
        var refused = Refused();
        for (var i = 0; i < jobs.Length && refused is not null; i++)
        {
            var job = jobs[i];
            if (job.ShowEnd <= showStartMs)
            {
                startMs = Math.Max(startMs, job.ShowEnd);
                job.End = Math.Min(job.End, startMs);
            }
            else if (job.ShowStart >= showEndMs && !job.Running)
            {
                endMs = Math.Min(endMs, job.ShowStart);
                job.Start = Math.Max(job.Start, endMs);
            }
            else continue;
            if (job.Start != jobs[i].Start || job.End != jobs[i].End) shorter[job.Id] = (job.Id, job.Start, job.End);
            jobs[i] = job;
            refused = Refused();
        }
        return new(refused, startMs, endMs, refused is null ? shorter.Values.ToArray() : []);
    }

    // Shortens the others. The caller books or moves the show itself, in the same transaction.
    internal static void MakeRoom(NativeSqlite db, Room room)
    {
        if (!db.IsInTransaction) throw new InvalidOperationException("schedule-transaction-required");
        foreach (var (job, start, end) in room.Shorter)
            db.Execute("UPDATE jobs SET start_ms=?,end_ms=?,version=version+1 WHERE id=? AND state IN ('scheduled','recording')", start, end, job);
    }
}
