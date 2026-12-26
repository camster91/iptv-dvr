namespace Dvr.Host;

internal sealed record OutlookJob(string Id, string Title, long StartMs, long EndMs);
internal sealed record ClashWindow(long StartMs, long EndMs, int Count, string Level, IReadOnlyList<OutlookJob> Jobs);

// Read-only look ahead: where bookings overlap, and whether the disk has room for them.
internal static class ScheduleOutlook
{
    internal static readonly TimeSpan Horizon = TimeSpan.FromDays(7);
    // Used when there are no past recordings to learn from (typical HD MPEG-TS).
    internal const long DefaultBytesPerHour = 3L * 1024 * 1024 * 1024;

    // Sweep the bookings and return each stretch of time where two or more overlap.
    // "over" means more than the DVR may record at once; "court" means more court shows than the owner allows;
    // "overlap" means they share streams.
    internal static IReadOnlyList<ClashWindow> Clashes(IEnumerable<OutlookJob> jobs, int limit)
    {
        var list = jobs.Where(j => j.EndMs > j.StartMs).ToArray();
        var edges = list.SelectMany(j => new[] { j.StartMs, j.EndMs }).Distinct().Order().ToArray();
        var windows = new List<ClashWindow>();
        for (var i = 0; i + 1 < edges.Length; i++)
        {
            var (from, to) = (edges[i], edges[i + 1]);
            var active = list.Where(j => j.StartMs < to && j.EndMs > from).OrderBy(j => j.StartMs).ThenBy(j => j.Id, StringComparer.Ordinal).ToArray();
            if (active.Length < 2) continue;
            var level = active.Length > limit ? "over"
                : active.Count(j => BookingLimits.IsCourtShow(j.Title)) > BookingLimits.CourtShows ? "court" : "overlap";
            // Merge with the previous stretch when the same bookings continue.
            if (windows.Count > 0 && windows[^1].EndMs == from && windows[^1].Jobs.Select(j => j.Id).SequenceEqual(active.Select(j => j.Id)))
                windows[^1] = windows[^1] with { EndMs = to };
            else windows.Add(new(from, to, active.Length, level, active));
        }
        return windows;
    }

    internal static object Read(DvrStore store, StorageGate storage)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var until = now + (long)Horizon.TotalMilliseconds;
        var jobs = store.Db.Query("""
            SELECT id,title,start_ms,end_ms FROM jobs WHERE state IN ('scheduled','recording') AND end_ms>? AND start_ms<?
            ORDER BY start_ms,id
            """, now, until).Select(r => new OutlookJob((string)r["id"]!, (string)r["title"]!, (long)r["start_ms"]!, (long)r["end_ms"]!)).ToArray();
        var refused = store.Db.Query("""
            SELECT id,title,start_ms,end_ms FROM jobs WHERE state='conflict' AND end_ms>? ORDER BY start_ms,id LIMIT 50
            """, now).Select(r => new OutlookJob((string)r["id"]!, (string)r["title"]!, (long)r["start_ms"]!, (long)r["end_ms"]!)).ToArray();
        var clashes = Clashes(jobs, IngestPolicy.Max);
        var upcomingMs = jobs.Sum(j => j.EndMs - Math.Max(j.StartMs, now));
        var bytesPerHour = BytesPerHour(store, now);
        var needed = (long)(upcomingMs / 3_600_000.0 * bytesPerHour);
        var status = storage.Check();
        var reserve = store.Db.Scalar<long?>("SELECT reserve_bytes FROM settings WHERE id=1") ?? 0;
        var quota = store.Db.Scalar<long?>("SELECT quota_bytes FROM settings WHERE id=1");
        long? room = status.Reason is null or "dvr-quota-exceeded" or "free-space-reserve-reached" ? status.AdditionalCapacityBytes : null;
        return new
        {
            streamLimit = IngestPolicy.Max,
            courtLimit = BookingLimits.CourtShows == int.MaxValue ? (int?)null : BookingLimits.CourtShows,
            clashes = clashes.Select(c => new { startMs = c.StartMs, endMs = c.EndMs, count = c.Count, level = c.Level,
                jobs = c.Jobs.Select(j => new { id = j.Id, title = j.Title, startMs = j.StartMs, endMs = j.EndMs }) }),
            notBooked = refused.Select(j => new { id = j.Id, title = j.Title, startMs = j.StartMs, endMs = j.EndMs }),
            disk = new
            {
                usedBytes = status.UsedBytes, freeBytes = storage.AvailableFreeBytes(), reserveBytes = reserve, quotaBytes = quota,
                roomBytes = room, upcomingHours = Math.Round(upcomingMs / 3_600_000.0, 1), bytesPerHour,
                neededBytes = needed, enough = room is null ? (bool?)null : room.Value >= needed,
                hoursOfRoom = room is null || bytesPerHour <= 0 ? (double?)null : Math.Round(room.Value / (double)bytesPerHour, 1)
            }
        };
    }

    // Average size per hour of the last 30 days of recordings.
    internal static long BytesPerHour(DvrStore store, long nowMs)
    {
        var row = store.Db.Query("""
            SELECT COALESCE(SUM(s.byte_length),0) AS bytes,COALESCE(SUM(s.duration_seconds),0.0) AS seconds
            FROM recording_segments s WHERE s.sealed_ms>? AND s.duration_seconds>0 AND s.byte_length>0
            """, nowMs - 30L * 86_400_000).Single();
        var seconds = Convert.ToDouble(row["seconds"]);
        return seconds >= 600 ? (long)(Convert.ToDouble(row["bytes"]) / seconds * 3600) : DefaultBytesPerHour;
    }
}
