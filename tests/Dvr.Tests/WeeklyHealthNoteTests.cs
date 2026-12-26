using Dvr.Host;
using static R43Fixture;

internal static class WeeklyHealthNoteTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        var zone = HomeTime.Zone;
        yield return ("weekly-note-due-sunday-morning-once", () =>
        {
            var sunday10 = new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero); // 10:00 Toronto
            Require(WeeklyHealthNote.Due(sunday10, zone, null), "first Sunday not due");
            Require(!WeeklyHealthNote.Due(sunday10, zone, sunday10.AddHours(-1).ToUnixTimeMilliseconds()), "sent twice");
            Require(WeeklyHealthNote.Due(sunday10, zone, sunday10.AddDays(-7).ToUnixTimeMilliseconds()), "next week not due");
            Require(!WeeklyHealthNote.Due(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero), zone, null), "7 am due");
            Require(!WeeklyHealthNote.Due(new DateTimeOffset(2026, 12, 28, 15, 0, 0, TimeSpan.Zero), zone, null), "Monday due");
        });
        yield return ("weekly-note-text-is-plain", () => WithStore((store, now) =>
        {
            Job(store, "ok", "c", now - 86_400_000, now - 82_800_000, state: "complete", title: "Good Show");
            Job(store, "bad", "c", now - 86_400_000, now - 82_800_000, state: "failed", title: "Lost Show");
            Job(store, "next", "c", now + 86_400_000, now + 90_000_000, title: "Tomorrow");
            var text = WeeklyHealthNote.Compose(store, new StorageGate(store), DateTimeOffset.UtcNow);
            Require(text.Contains("1 saved") && text.Contains("1 failed") && text.Contains("Lost Show") && text.Contains("1 booked"), text);
            Require(!text.Contains("All good"), "all good despite failure: " + text);
        }));
        yield return ("weekly-note-mentions-shows-that-could-not-be-booked", () => WithStore((store, now) =>
        {
            var root = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=1048576,root_volume=?,root_file_id=? WHERE id=1", root.Volume, root.FileId);
            string Text() => WeeklyHealthNote.Compose(store, new StorageGate(store), DateTimeOffset.UtcNow);
            Require(Text().Contains("room for about 0 more hours"), "hours: " + Text());
            store.Db.Execute("UPDATE settings SET quota_bytes=? WHERE id=1", ScheduleOutlook.DefaultBytesPerHour);
            Require(Text().Contains("room for about 1 more hour ("), "one hour: " + Text());
            Require(Text().Contains("All good"), "quiet week: " + Text());
            store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES('x','c','Clash',?,?,'conflict','r-x',?)", now + 3_600_000, now + 7_200_000, now);
            Require(Text().Contains("1 show couldn't be booked") && !Text().Contains("All good"), "refused booking hidden: " + Text());
        }));
    }
}
