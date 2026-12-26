namespace Dvr.Host;

// One plain line every morning: is all well, and what recorded. Goes wherever alerts go, and is shown on the status page.
internal static class DailyLine
{
    private const long Day = 86_400_000;

    internal static void Migrate(DvrStore store) => store.TryMigrate("ALTER TABLE weekly_note_state ADD COLUMN daily_sent_ms INTEGER");

    // From 9 am local, once a day. Sunday has the weekly note.
    internal static bool Due(DateTimeOffset utc, TimeZoneInfo zone, long? lastSentMs)
    {
        var local = TimeZoneInfo.ConvertTime(utc, zone);
        if (local.DayOfWeek == DayOfWeek.Sunday || local.Hour < 9) return false;
        return lastSentMs is not { } last || TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(last), zone).Date < local.Date;
    }

    internal static string Compose(DvrStore store, IReadOnlyList<OkLine> lines, long now)
    {
        string Named(string state) => string.Join(", ", lines.Where(l => l.State == state).Select(l => l.Name));
        var fix = Named("bad"); var look = Named("look");
        var health = fix.Length > 0 ? $"❌ DVR: needs fixing: {fix}." + (look.Length > 0 ? $" Also check: {look}." : "")
            : look.Length > 0 ? $"⚠️ DVR: check: {look}." : "✅ DVR: all is well.";
        long Ended(string states) => store.Db.Scalar<long>($"SELECT COUNT(*) FROM jobs WHERE end_ms>? AND end_ms<=? AND state IN ({states})", now - Day, now);
        var saved = Ended("'complete','partial'"); var lost = Ended("'failed','missed','blocked'");
        var ahead = store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE state='scheduled' AND start_ms>? AND start_ms<=?", now, now + Day);
        return $"{health} {saved} show{(saved == 1 ? "" : "s")} recorded in the last day, {(lost > 0 ? $"{lost} didn't, " : "")}{ahead} booked for the next.";
    }
}

internal sealed class DailyLineWorker(DvrStore store, StorageGate storage, IConfiguration config, ILogger<DailyLineWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var places = Alerts.To(store, config); var now = DateTimeOffset.UtcNow;
                if (!places.Any || !Helpers.On(store, Helpers.Daily) || !DailyLine.Due(now, HomeTime.Zone, store.Db.Scalar<long?>("SELECT daily_sent_ms FROM weekly_note_state WHERE id=1"))) continue;
                var lines = await EverythingOk.Look(store, storage, config, stoppingToken);
                if (await Alerts.Send(places, DailyLine.Compose(store, lines, now.ToUnixTimeMilliseconds()), null, stoppingToken) is { } problem) logger.LogWarning("The daily line was not sent. {Problem}", problem);
                else store.Db.Execute("UPDATE weekly_note_state SET daily_sent_ms=? WHERE id=1", now.ToUnixTimeMilliseconds());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("The daily line was not sent ({Type})", ex.GetType().Name); }
        }
    }
}
