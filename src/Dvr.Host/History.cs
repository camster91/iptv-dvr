namespace Dvr.Host;

internal sealed record HistoryEntry(string Id, string Kind, long AtMs, string Title, string Text, string? RecordingId);

// What went wrong with recordings, and what the DVR put right by itself. Everything here is read from what the
// recorder and the helpers write down anyway.
internal static class History
{
    internal const string Problem = "problem", Fixed = "fixed";
    internal const int Days = 30;
    // A second or two is lost at every reconnect. That is not worth anyone's time.
    private const long WorthTelling = 60_000;

    internal static IReadOnlyList<HistoryEntry> List(DvrStore store, long now, int days = Days)
    {
        var since = now - days * 86_400_000L;
        return Problems(store, since, now).Concat(Repairs(store, since, now)).OrderByDescending(e => e.AtMs).ThenBy(e => e.Id, StringComparer.Ordinal).Take(300).ToArray();
    }

    // One entry for each recording that is missing, short or wrong. It counts as fixed once the show was recorded again.
    internal static IEnumerable<HistoryEntry> Problems(DvrStore store, long since, long now)
    {
        foreach (var row in store.Db.Query("""
            SELECT r.id,r.status,j.title,j.state,j.reason,MAX(j.end_ms,COALESCE(r.finished_ms,0)) AS at_ms,k.code,k.detail,v.reason AS review,
              (SELECT SUM(COALESCE(g.end_ms,g.start_ms)-g.start_ms) FROM gaps g WHERE g.recording_id=r.id) AS missing_ms,
              EXISTS(SELECT 1 FROM gaps g WHERE g.recording_id=r.id AND g.cause='storage-limit-reached') AS full,
              n.state AS again_state,n.start_ms AS again_ms
            FROM recordings r JOIN jobs j ON j.id=r.job_id
            LEFT JOIN recording_checks k ON k.recording_id=r.id AND k.dismissed=0 LEFT JOIN recording_content_reviews v ON v.recording_id=r.id
            LEFT JOIN redo_bookings b ON b.recording_id=r.id LEFT JOIN jobs n ON n.id=b.job_id
            WHERE j.end_ms BETWEEN ? AND ? AND j.state IN ('failed','missed','blocked','partial','complete')
              AND NOT EXISTS(SELECT 1 FROM stopped_recordings x WHERE x.recording_id=r.id)
            ORDER BY j.end_ms DESC,r.id LIMIT 500
            """, since, now))
        {
            if (Trouble(row) is not { } text) continue;
            var again = row["again_state"] as string;
            var saved = again is "complete";
            if (saved) text += $" It was recorded again on {When((long)row["again_ms"]!)}.";
            else if (again is "scheduled" or "recording" or "finalizing") text += $" It is booked again for {When((long)row["again_ms"]!)}.";
            yield return new((string)row["id"]!, saved ? Fixed : Problem, (long)row["at_ms"]!, (string)row["title"]!, text, (string)row["id"]!);
        }
    }

    private static string? Trouble(IReadOnlyDictionary<string, object?> row)
    {
        var state = (string)row["state"]!; var status = (string)row["status"]!;
        if (state == "missed") return "Nothing was recorded. The DVR was off, or had no free stream, while the show was on.";
        if (state == "blocked") return "The recording stopped and the DVR could not carry on with it.";
        if (status == "failed") return row["reason"] is KnownProviderSlate.Code
            ? "Nothing was recorded. The provider only sent a notice instead of the show." : "Nothing was recorded. The channel sent no picture.";
        if (row["review"] is "wrong-programme") return "You marked this as the wrong show.";
        if (row["review"] is not null) return null;
        var full = (long)row["full"]! == 1;
        if (row["missing_ms"] is long missing && missing >= WorthTelling)
        {
            var minutes = Math.Max(1, (missing + 30_000) / 60_000);
            return $"About {minutes} minute{(minutes == 1 ? " is" : "s are")} missing. " + (full ? "The DVR ran out of recording space." : "The channel cut out.");
        }
        if (full) return "The end is missing. The DVR ran out of recording space.";
        return row["code"] is string code ? ShowCheck.Text(code, row["detail"] as string) : null;
    }

    private static IEnumerable<HistoryEntry> Repairs(DvrStore store, long since, long now)
    {
        foreach (var row in store.Db.Query("""
            SELECT m.job_id,m.at_ms,m.from_ms,m.to_ms,j.title,r.id AS recording_id FROM booking_moves m JOIN jobs j ON j.id=m.job_id LEFT JOIN recordings r ON r.job_id=j.id
            WHERE m.at_ms BETWEEN ? AND ? AND m.from_ms<>m.to_ms ORDER BY m.at_ms DESC LIMIT 100
            """, since, now))
            yield return Entry("move-" + row["job_id"] + "-" + row["at_ms"], row, $"The guide moved this show from {When((long)row["from_ms"]!)} to {When((long)row["to_ms"]!)}. The booking moved with it.");
        foreach (var row in store.Db.Query("""
            SELECT k.job_id,k.checked_ms AS at_ms,j.title,r.id AS recording_id,was.name AS was,use.name AS use FROM preroll_checks k JOIN jobs j ON j.id=k.job_id LEFT JOIN recordings r ON r.job_id=j.id
            LEFT JOIN channels was ON was.id=k.channel_id LEFT JOIN channels use ON use.id=k.switched_channel_id
            WHERE k.checked_ms BETWEEN ? AND ? AND k.outcome='dead' AND k.switched_channel_id IS NOT NULL ORDER BY k.checked_ms DESC LIMIT 100
            """, since, now))
            yield return Entry("check-" + row["job_id"], row, $"{Name(row["was"])} wasn\u2019t working just before the start, so the DVR used {Name(row["use"])}.");
        foreach (var row in store.Db.Query("""
            SELECT e.recording_id,MAX(e.started_ms) AS at_ms,COUNT(*) AS times,r.title FROM recording_epochs e JOIN recordings r ON r.id=e.recording_id
            WHERE e.started_ms BETWEEN ? AND ? AND e.reason='feed-fallback' GROUP BY e.recording_id ORDER BY at_ms DESC LIMIT 100
            """, since, now))
            yield return Entry("switch-" + row["recording_id"], row, (long)row["times"]! == 1
                ? "The channel cut out during the recording, so the DVR went on with a backup copy of it."
                : $"The channel cut out during the recording. The DVR switched to a backup copy {row["times"]} times.");
        foreach (var row in store.Db.Query("""
            SELECT x.recording_id,x.at_ms,x.pieces,r.title FROM recording_joins x JOIN recordings r ON r.id=x.recording_id
            WHERE x.at_ms BETWEEN ? AND ? AND x.state NOT IN ('failed','copied') AND x.pieces>1 ORDER BY x.at_ms DESC LIMIT 100
            """, since, now))
            yield return Entry("join-" + row["recording_id"], row, $"The recording was in {row["pieces"]} pieces. The DVR made one file of them.");
        foreach (var row in store.Db.Query("""
            SELECT c.job_id,c.at_ms,c.seconds,j.title,r.id AS recording_id FROM clock_bookings c JOIN jobs j ON j.id=c.job_id LEFT JOIN recordings r ON r.job_id=j.id
            WHERE c.at_ms BETWEEN ? AND ? ORDER BY c.at_ms DESC LIMIT 100
            """, since, now))
        {
            var seconds = (long)row["seconds"]!; var minutes = Math.Max(1, (Math.Abs(seconds) + 30) / 60);
            yield return Entry("clock-" + row["job_id"], row, $"This channel usually runs about {minutes} minute{(minutes == 1 ? "" : "s")} {(seconds > 0 ? "late" : "early")}, so the DVR changed the recording times to match.");
        }
    }

    private static HistoryEntry Entry(string id, IReadOnlyDictionary<string, object?> row, string text) =>
        new(id, Fixed, (long)row["at_ms"]!, (string)row["title"]!, text, row["recording_id"] as string);

    private static string Name(object? name) => name is string text ? GuideMatch.DisplayName(text) : "another copy";

    internal static string When(long ms) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(ms), HomeTime.Zone)
        .ToString("ddd MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
}
