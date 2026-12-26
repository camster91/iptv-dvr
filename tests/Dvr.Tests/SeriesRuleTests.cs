using Dvr.Host;
using Microsoft.Extensions.Logging.Abstractions;
using static R43Fixture;

internal static class SeriesRuleTests
{
    private static string[] Booked(DvrStore store) => store.Db.Query("SELECT channel_id FROM jobs WHERE state='scheduled' ORDER BY start_ms").Select(r => (string)r["channel_id"]!).ToArray();

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("rule-following-a-show-records-it", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("few", "few", "Few TV"), ("many", "many", "Many TV")], [("few", "Judge", 30, 30, "dd_progid:EP1.1"),
                ("many", "Judge", 90, 30, "dd_progid:EP1.2"), ("many", "Judge", 180, 30, "dd_progid:EP1.3")], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var watch = SeriesStationTests.Ready(store, now);
            // Picked from a list of shows, so without a channel: the station that has it most often.
            var rule = watch.Follow("u", new FollowSeries(ExtraTimeTests.Airing(store, "Judge")));
            Require(rule is { Mode: "auto", FeedId: "many", PrePaddingSeconds: 60, PostPaddingSeconds: 180 }, rule.ToString());
            watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(Booked(store).SequenceEqual(["many", "many"]), "booked " + string.Join(",", Booked(store)));
            // Paused, and then followed again from the guide.
            rule = watch.List("u").Single();
            watch.Edit("u", rule.Id, new EditSubscription("paused", rule.Version, 60, 180, 5, true));
            var again = watch.Follow("u", new FollowSeries(ExtraTimeTests.Airing(store, "Judge")));
            Require(again is { Mode: "auto", KeepLast: 5, NewOnly: true } && again.Id == rule.Id, again.ToString());
        }));
        yield return ("rule-removed-with-its-bookings-and-followed-again", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("a", "a", "One")], [("a", "Judge", 60, 30, "dd_progid:EP1.1"), ("a", "Judge", 180, 30, "dd_progid:EP1.2"), ("a", "News", 300, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var watch = SeriesStationTests.Ready(store, now);
            Require(ExtraTimeTests.Book(store, "News", "a", 0, 0) is null, "news");
            SeriesSubscription Follow()
            {
                var rule = watch.Follow("u", new FollowSeries(ExtraTimeTests.Airing(store, "Judge"), "a"));
                watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
                return watch.List("u").Single();
            }
            var first = Follow();
            Require(first.Booked == 2, "booked " + first.Booked);
            // One episode the owner didn't want. That choice outlives the rule.
            new RecordingLibraryCommands(store).BrowserCancel(store.Db.Scalar<string>("SELECT id FROM jobs WHERE title='Judge' ORDER BY start_ms LIMIT 1")!);
            watch.Remove("u", first.Id, cancelBooked: true);
            Require(watch.List("u").Count == 0 && Booked(store).Length == 1, "left: " + Booked(store).Length);
            var back = Follow().Booked;
            Require(back == 1, back + " booked: episodes of a show that was dropped don't come back, or the unwanted one does");
            watch.Remove("u", watch.List("u").Single().Id, cancelBooked: false);
            Require(Booked(store).Length == 2, "bookings went without being asked");
        }));
        yield return ("rule-new-episodes-only-skips-repeats", () => BookingLimitsTests.WithLimit(4, () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("a", "a", "One")], [("a", "Judge", 60, 30, "dd_progid:EP1.1"), ("a", "Judge", 120, 30, "dd_progid:EP1.2"),
                ("a", "Judge", 180, 30, "dd_progid:EP1.3"), ("a", "Judge", 240, 30, "dd_progid:EP1.4")], DateTimeOffset.FromUnixTimeMilliseconds(now));
            store.Db.Execute("UPDATE guide_airings SET is_repeat=1 WHERE episode_key LIKE '%1.1'");
            store.Db.Execute("UPDATE guide_airings SET original_air_date='2001-02-03' WHERE episode_key LIKE '%1.2'");
            store.Db.Execute("UPDATE guide_airings SET original_air_date='2001-02-03',is_new=1 WHERE episode_key LIKE '%1.3'");
            var watch = SeriesStationTests.Ready(store, now);
            var rule = watch.Follow("u", new FollowSeries(ExtraTimeTests.Airing(store, "Judge"), "a"));
            watch.Edit("u", rule.Id, new EditSubscription("auto", rule.Version, 0, 0, NewOnly: true));
            watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(store.Db.Query("SELECT p.episode_key FROM jobs j JOIN programmes p ON p.id=j.programme_id ORDER BY j.start_ms").Select(r => ((string)r["episode_key"]!)[^1]).SequenceEqual("34"), "booked a repeat, or missed a new one");
        })));
        yield return ("rule-keeps-only-the-newest-episodes", () => WithStore((store, now) =>
        {
            var watch = SeriesStationTests.Ready(store, now);
            var plex = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(store.MediaRoot)!, "plex", "Judge")).Parent!.FullName;
            store.Db.Execute("CREATE TABLE IF NOT EXISTS plex_exports(recording_id TEXT PRIMARY KEY,state TEXT,filename TEXT,file_volume TEXT,file_id TEXT)");
            for (var i = 1; i <= 5; i++)
            {
                Job(store, "e" + i, "a", now - i * 86_400_000L, now - i * 86_400_000L + 1, "complete", title: i == 5 ? "Other" : "Judge");
                var file = Path.Combine(plex, "Judge", $"e{i}.mkv");
                File.WriteAllText(file, "video");
                var id = OwnedFileDeletion.ReadFile(file);
                store.Db.Execute("INSERT INTO plex_exports(recording_id,state,filename,file_volume,file_id) VALUES(?,'delivered',?,?,?)", "r-e" + i, $"Judge/e{i}.mkv", id.Volume, id.FileId);
            }
            store.Db.Execute("UPDATE recordings SET has_media=1,finished_ms=1");
            store.Db.Execute("UPDATE recordings SET keep_flag=1 WHERE id='r-e3'");
            store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version,keep_last) VALUES('w','u',1,'g','a','Judge','judge','auto',1,0)");
            var retention = new RetentionService(store, NullLogger<RetentionService>.Instance);
            KeepLast.Run(store, retention, plex, default);
            string Left() => store.Db.Scalar<string>("SELECT GROUP_CONCAT(id) FROM (SELECT id FROM recordings WHERE deletion_state='none' ORDER BY id)")!;
            Require(Left() == "r-e1,r-e2,r-e3,r-e4,r-e5", "deleted without being asked: " + Left());
            store.Db.Execute("UPDATE series_subscriptions SET keep_last=1");
            KeepLast.Run(store, retention, plex, default);
            Require(Left() == "r-e1,r-e3,r-e5", "left " + Left()); // the newest, the one marked Keep and the other show
            Require(string.Join(",", Directory.GetFiles(Path.Combine(plex, "Judge")).Select(Path.GetFileNameWithoutExtension).Order()) == "e1,e3,e5", "the Plex copies don't match");
        }));
    }
}
