using System.Globalization;
using System.Text;

namespace Dvr.Host;

// A short weekly summary: what recorded, what failed, which feeds are weak, disk room and the week ahead.
// It goes wherever alerts go; without alerts nothing is sent (the preview still works).
internal static class WeeklyHealthNote
{
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS weekly_note_state(id INTEGER PRIMARY KEY CHECK(id=1), last_sent_ms INTEGER, last_error TEXT);
        INSERT OR IGNORE INTO weekly_note_state(id) VALUES(1);
        """);

    // Sunday 9 am local, once per week.
    internal static bool Due(DateTimeOffset utc, TimeZoneInfo zone, long? lastSentMs)
    {
        var local = TimeZoneInfo.ConvertTime(utc, zone);
        if (local.DayOfWeek != DayOfWeek.Sunday || local.Hour < 9) return false;
        return lastSentMs is null || utc.ToUnixTimeMilliseconds() - lastSentMs.Value > 6L * 86_400_000;
    }

    internal static string Compose(DvrStore store, StorageGate storage, DateTimeOffset utc, IReadOnlyList<PlexChannel>? channels = null)
    {
        var now = utc.ToUnixTimeMilliseconds(); var weekAgo = now - 7L * 86_400_000;
        var counts = store.Db.Query("""
            SELECT j.state,COUNT(*) AS n FROM jobs j WHERE j.end_ms>? AND j.end_ms<=? GROUP BY j.state
            """, weekAgo, now).ToDictionary(r => (string)r["state"]!, r => (long)r["n"]!);
        long Count(params string[] states) => states.Sum(s => counts.GetValueOrDefault(s));
        var failedTitles = store.Db.Query("""
            SELECT title FROM jobs WHERE end_ms>? AND end_ms<=? AND state IN ('failed','missed','blocked') ORDER BY end_ms DESC LIMIT 5
            """, weekAgo, now).Select(r => (string)r["title"]!).ToArray();
        var weak = store.Db.Query("""
            SELECT c.name,COUNT(*) AS runs,COUNT(h.source_error) AS errors FROM feed_capture_samples h JOIN channels c ON c.id=h.channel_id
            WHERE h.observed_ms>? GROUP BY h.channel_id HAVING COUNT(h.source_error)>0 ORDER BY errors DESC,runs DESC LIMIT 3
            """, weekAgo).Select(r => $"{GuideMatch.DisplayName((string)r["name"]!)} (cut out {r["errors"]} of {r["runs"]})").ToArray();
        var ahead = store.Db.Query("""
            SELECT id,title,start_ms,end_ms FROM jobs WHERE state='scheduled' AND start_ms>? AND start_ms<?
            """, now, now + 7L * 86_400_000).Select(r => new OutlookJob((string)r["id"]!, (string)r["title"]!, (long)r["start_ms"]!, (long)r["end_ms"]!)).ToArray();
        var over = ScheduleOutlook.Clashes(ahead, IngestPolicy.Max).Count(c => c.Level == "over");
        var refused = store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE state='conflict' AND end_ms>?", now);
        var status = storage.Check();
        var room = status.Reason is null or "dvr-quota-exceeded" or "free-space-reserve-reached" ? status.AdditionalCapacityBytes : (long?)null;
        var perHour = ScheduleOutlook.BytesPerHour(store, now);

        var warnings = HealthWarnings.List(store, utc);
        var text = new StringBuilder();
        text.AppendLine("📺 DVR weekly check");
        foreach (var warning in warnings) text.AppendLine("⚠️ " + warning.Text);
        text.AppendLine($"Last 7 days: {Count("complete")} saved, {Count("partial")} saved with gaps, {Count("failed", "missed", "blocked")} failed.");
        if (failedTitles.Length > 0) text.AppendLine("Didn't record: " + string.Join(", ", failedTitles) + ".");
        if (weak.Length > 0) text.AppendLine("Weakest channels: " + string.Join("; ", weak) + ".");
        if (FeedScan.Note(store, channels ?? [], utc) is { } check) text.AppendLine(check);
        text.AppendLine($"Next 7 days: {ahead.Length} booked" + (over > 0 ? $", {over} clash{(over == 1 ? "" : "es")} where not everything can record." : "."));
        if (refused > 0) text.AppendLine($"{refused} show{(refused == 1 ? "" : "s")} couldn't be booked because other recordings are on at the same time.");
        if (room is { } bytes)
        {
            var hours = (long)Math.Round(bytes / (double)Math.Max(1, perHour));
            text.AppendLine($"Disk: room for about {hours.ToString(CultureInfo.InvariantCulture)} more hour{(hours == 1 ? "" : "s")} ({(bytes / 1073741824.0).ToString("0", CultureInfo.InvariantCulture)} GB).");
        }
        else text.AppendLine("Disk: couldn't check the recording drive.");
        if (Count("failed", "missed", "blocked") == 0 && weak.Length == 0 && over == 0 && refused == 0 && room is not null && warnings.Count == 0) text.AppendLine("All good. 👍");
        return text.ToString().TrimEnd();
    }
}

internal sealed class WeeklyHealthNoteWorker(DvrStore store, StorageGate storage, IConfiguration config, PlexChannels channels, ILogger<WeeklyHealthNoteWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var places = Alerts.To(store, config);
                if (!places.Any || !WeeklyHealthNote.Due(DateTimeOffset.UtcNow, HomeTime.Zone, store.Db.Scalar<long?>("SELECT last_sent_ms FROM weekly_note_state WHERE id=1"))) continue;
                var problem = await Alerts.Send(places, WeeklyHealthNote.Compose(store, storage, DateTimeOffset.UtcNow, channels.List()), null, stoppingToken);
                if (problem is null) store.Db.Execute("UPDATE weekly_note_state SET last_sent_ms=?,last_error=NULL WHERE id=1", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                else { store.Db.Execute("UPDATE weekly_note_state SET last_error=? WHERE id=1", problem); logger.LogWarning("The weekly note was not sent. {Problem}", problem); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("The weekly note was not sent ({Type})", ex.GetType().Name); }
        }
    }
}
