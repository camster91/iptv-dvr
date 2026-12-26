using Dvr.Host;
using static R43Fixture;

internal static class DailyLineTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases() => [("daily-line-says-in-one-line-whether-all-is-well", OneLine)];

    private static void OneLine() => WithStore((store, now) =>
    {
        SeriesStationTests.Ready(store, now);
        const long hour = 3_600_000; var zone = TimeZoneInfo.Utc;
        // Every morning after nine, once; Sunday has the weekly note.
        var friday = new DateTimeOffset(2026, 3, 6, 9, 5, 0, TimeSpan.Zero);
        Require(DailyLine.Due(friday, zone, null) && !DailyLine.Due(friday.AddHours(-1), zone, null), "not at nine in the morning");
        Require(!DailyLine.Due(friday.AddHours(3), zone, friday.ToUnixTimeMilliseconds()), "twice in one day");
        Require(DailyLine.Due(friday.AddDays(1).AddMinutes(-4), zone, friday.ToUnixTimeMilliseconds()), "skipped the next day");
        Require(!DailyLine.Due(friday.AddDays(2), zone, null), "sent next to the weekly note");

        Job(store, "good", "c", now - 3 * hour, now - 2 * hour, "complete");
        Job(store, "next", "c", now + 2 * hour, now + 3 * hour);
        Job(store, "later", "c", now + 30 * hour, now + 31 * hour);
        OkLine[] fine = [new("disk", "Disk space", "ok", ""), new("plex", "Plex", "off", "")];
        var line = DailyLine.Compose(store, fine, now);
        Require(line == "✅ DVR: all is well. 1 show recorded in the last day, 1 booked for the next.", "a good day reads: " + line);

        Job(store, "bad", "c", now - 5 * hour, now - 4 * hour, "failed");
        line = DailyLine.Compose(store, [new("disk", "Disk space", "bad", ""), new("guide", "TV guide", "look", "")], now);
        Require(line == "❌ DVR: needs fixing: Disk space. Also check: TV guide. 1 show recorded in the last day, 1 didn't, 1 booked for the next.", "a bad day reads: " + line);
        line = DailyLine.Compose(store, [new("guide", "TV guide", "look", "")], now);
        Require(line.StartsWith("⚠️ DVR: check: TV guide. ", StringComparison.Ordinal) && !line.Contains('\n'), "a so-so day reads: " + line);
        Require(Helpers.On(store, Helpers.Daily), "off until someone finds the switch");
        Helpers.Set(store, Helpers.Daily, false); Require(!Helpers.On(store, Helpers.Daily), "can't be switched off");
    });
}
