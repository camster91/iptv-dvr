using Dvr.Host;
using static R43Fixture;

internal static class SeriesStationTests
{
    private const long Day = 86_400_000;

    internal static SeriesWatch Ready(DvrStore store, long now)
    {
        var root = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
        store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=107374182400,root_volume=?,root_file_id=? WHERE id=1", root.Volume, root.FileId);
        store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','fixture','unused',1,?)", now);
        store.Db.Execute("UPDATE channels SET enabled=1");
        var storage = new ReadOnlyStorageObservation(store);
        var readiness = new RecordingReadinessService(store, new FindService(store), storage);
        return new SeriesWatch(store, readiness, new RecordingIntentService(store, readiness, storage, new SchedulingService(store)));
    }

    private static SeriesSubscription Follow(DvrStore store, SeriesWatch watch, string title, string feed)
    {
        var airing = store.Db.Scalar<string>("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN channels c ON c.guide_key=g.guide_key AND c.source_id=g.source_id WHERE a.title=? AND c.id=? ORDER BY a.start_ms", title, feed)!;
        var rule = watch.Follow("u", new FollowSeries(airing, feed));
        return watch.Edit("u", rule.Id, new EditSubscription("auto", rule.Version, 0, 0));
    }

    private static string Booked(DvrStore store) => string.Join(",", store.Db.Query("SELECT channel_id FROM jobs WHERE state='scheduled' ORDER BY start_ms").Select(r => (string)r["channel_id"]!));

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("series-unnumbered-airings-of-a-numbered-show-are-booked", () => BookingLimitsTests.WithLimit(4, () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("f", "g", "One")], [("g", "Judge", 60, 30, "dd_progid:EP1.1"), ("g", "Judge", 120, 30, "dd_progid:EP1.1"),
                ("g", "Judge", 180, 30, null), ("g", "Judge", 240, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var watch = Ready(store, now);
            var rule = Follow(store, watch, "Judge", "f");
            for (var i = 0; i < 2; i++) watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(Booked(store) == "f,f,f", "booked " + Booked(store));
            Require(watch.List("u").Single().Booked == 3, "the rule doesn't say what's booked");
        })));
        yield return ("series-moves-to-another-station-and-back", () => BookingLimitsTests.WithLimit(4, () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            SeedSource(store, "old", "Old", [("home", "h", "Home TV")], [("h", "Judge", 60, 30, "dd_progid:EP1.1"), ("h", "Judge", 1200, 30, "dd_progid:EP1.4")], at);
            SeedSource(store, "new", "New", [("less", "l", "Less TV"), ("more", "m", "More TV"), ("off", "o", "Off TV")],
                [("l", "Judge", 300, 30, "dd_progid:EP1.2"), ("m", "Judge", 400, 30, "dd_progid:EP1.1"), ("m", "Judge", 500, 30, "dd_progid:EP1.3"),
                 ("o", "Judge", 600, 30, null), ("o", "Judge", 700, 30, null), ("o", "Judge", 800, 30, null)], at);
            var watch = Ready(store, now);
            store.Db.Execute("UPDATE channels SET enabled=0 WHERE id='off'");
            var rule = Follow(store, watch, "Judge", "home");
            void Check() => watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Check();
            Require(Booked(store) == "home,home" && watch.List("u").Single().OtherFeedId is null, "moved although its own station has the show: " + Booked(store));
            // The old provider is switched off. The show carries on elsewhere, but the episode already booked isn't recorded twice.
            store.Db.Execute("UPDATE sources SET enabled=0 WHERE id='old'");
            Check();
            Require(watch.List("u").Single() is { OtherFeedId: "more", OtherFeedName: "More TV", FeedId: "home" }, "didn't move to the station with the most airings");
            Require(Booked(store) == "home,more,home", "after moving: " + Booked(store));
            Require(watch.Matches("u", rule.Id, 0, "").Count == 2, "the airings shown aren't those of the station in use");
            store.Db.Execute("UPDATE sources SET enabled=1 WHERE id='old'");
            Check();
            Require(watch.List("u").Single().OtherFeedId is null && Booked(store) == "home,more,home", "didn't go back: " + Booked(store));
        })));
        yield return ("series-stays-put-between-weekly-episodes", () => BookingLimitsTests.WithLimit(4, () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("home", "h", "Home TV"), ("other", "o", "Other TV")], [("h", "Weekly", 60, 30, null), ("o", "Weekly", 90, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var watch = Ready(store, now);
            var rule = Follow(store, watch, "Weekly", "home");
            void Last(long daysAgo) => store.Db.Execute("UPDATE guide_airings SET start_ms=?,end_ms=? WHERE guide_id=(SELECT id FROM source_guides WHERE guide_key='h')", now - daysAgo * Day - 1000, now - daysAgo * Day);
            Last(6); watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(Booked(store) == "" && watch.List("u").Single().OtherFeedId is null, "a week between episodes moved the show");
            Last(9); watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(Booked(store) == "other", "a show its station dropped wasn't found elsewhere: " + Booked(store));
        })));
        yield return ("series-borrows-at-once-from-a-station-that-has-the-show-often", () => BookingLimitsTests.WithLimit(4, () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("home", "h", "Home TV"), ("twice", "t", "Twice TV"), ("often", "o", "Often TV")],
                [("h", "Daily", 60, 30, null), ("t", "Daily", 90, 30, null), ("t", "Daily", 150, 30, null),
                 ("o", "Daily", 200, 30, null), ("o", "Daily", 300, 30, null), ("o", "Daily", 400, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var watch = Ready(store, now);
            var rule = Follow(store, watch, "Daily", "home");
            // Home TV showed it an hour ago and lists no more of it.
            store.Db.Execute("UPDATE guide_airings SET start_ms=?,end_ms=? WHERE guide_id=(SELECT id FROM source_guides WHERE guide_key='h')", now - 5_400_000, now - 3_600_000);
            watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(Booked(store) == "often,often,often", "the show airs elsewhere but isn't booked: " + Booked(store));
            store.Db.Execute("UPDATE guide_airings SET start_ms=?,end_ms=? WHERE guide_id=(SELECT id FROM source_guides WHERE guide_key='h')", now + 36_000_000, now + 37_800_000);
            store.Db.Execute("UPDATE programmes SET start_ms=?,end_ms=? WHERE channel_id='home'", now + 36_000_000, now + 37_800_000);
            watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(watch.List("u").Single().OtherFeedId is null && Booked(store) == "often,often,often,home", "didn't go back: " + Booked(store));
        })));
        yield return ("series-clash-books-another-showing-of-the-same-episode", () => BookingLimitsTests.WithLimit(1, () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("home", "h", "Home TV"), ("other", "o", "Other TV"), ("busy", "b", "Busy TV")],
                [("h", "Judge", 60, 30, "dd_progid:EP1.1"), ("h", "Judge", 200, 30, "dd_progid:EP1.2"), ("h", "Judge", 300, 30, null),
                 // The first other showing of the clashing episode clashes as well; the second fits.
                 ("o", "Judge", 65, 30, "dd_progid:EP1.1"), ("o", "Judge", 400, 30, "dd_progid:EP1.1"), ("o", "Judge", 500, 30, "dd_progid:EP1.1"), ("o", "Judge", 600, 30, "dd_progid:EP1.2"),
                 ("b", "Film", 50, 60, null), ("b", "News", 295, 60, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var watch = Ready(store, now);
            var clash = store.Db.Scalar<string>("SELECT a.id FROM guide_airings a WHERE a.title='Judge' ORDER BY a.start_ms LIMIT 1")!;
            Job(store, "film", "busy", now + 50 * 60_000, now + 110 * 60_000);
            Job(store, "news", "busy", now + 295 * 60_000, now + 355 * 60_000);
            Require(ClashFixer.Find(store, clash, 0, 0, now, 3).Select(x => (x.StartMs - now) / 60_000).SequenceEqual([400, 500]), "wrong showings offered");
            var rule = Follow(store, watch, "Judge", "home");
            for (var i = 0; i < 3; i++) watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            // Episode 1 moves to the other station. Episode 2 fits where it is. The one without an episode can't be matched, so it's left.
            Require(Booked(store) == "busy,home,busy,other", "booked " + Booked(store));
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE state='scheduled' AND start_ms=?", now + 400 * 60_000) == 1, "not the soonest that fits");
            Require(watch.List("u").Single().OtherFeedId is null, "the whole series moved");
            // Room again: the episode is booked already, so the first showing isn't booked too.
            store.Db.Execute("UPDATE jobs SET state='cancelled' WHERE id='film'");
            watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(Booked(store) == "home,busy,other", "booked twice: " + Booked(store));
        })));
        yield return ("series-of-a-removed-channel-is-still-listed", () => WithStore((store, now) =>
        {
            var watch = Ready(store, now);
            store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version) VALUES('w','u',1,'g','gone','T','t','auto',1)");
            Require(watch.List("u").Single().Title == "T", "rule hidden");
            watch.CheckAsync("u", "w", default).GetAwaiter().GetResult();
        }));
    }
}
