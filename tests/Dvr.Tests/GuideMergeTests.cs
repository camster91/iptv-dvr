using Dvr.Host;
using static R43Fixture;

internal static class GuideMergeTests
{
    private const string List = "https://tv.example/list.m3u", Main = "https://tv.example/guide.xml";
    private static DateTimeOffset Hour(int ahead) { var now = DateTimeOffset.UtcNow; return new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(ahead); }

    // Books the show with this title and returns the booking.
    private static string Book(DvrStore store, string title, int before = 60, int after = 120)
    {
        var row = store.Db.Query("""
            SELECT * FROM programmes p WHERE title=? AND projection_state='current' AND NOT EXISTS(SELECT 1 FROM jobs j WHERE j.programme_id=p.id) ORDER BY start_ms LIMIT 1
            """, title).Single();
        var id = Guid.NewGuid().ToString("N");
        Job(store, id, (string)row["channel_id"]!, (long)row["start_ms"]! - before * 1000, (long)row["end_ms"]! + after * 1000, programme: (string)row["id"]!, title: title);
        return id;
    }

    private static CatalogImporter.GuideItem Show(string title, double hour, int minutes = 60, string key = "k")
    {
        var start = Hour(0).AddMinutes(hour * 60);
        return new(key, title, start, start.AddMinutes(minutes), null, "other");
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("guide-merge-fills-gaps-only", () =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var merged = GuideMerge.Combine([Show("A", 2), Show("C", 4)],
                [("x", [Show("Other", 2), Show("B", 3), Show("Overlaps", 3.5), Show("D", 5), Show("New station", 2, key: "z")]), ("y", [Show("Late", 3), Show("E", 6)])], now);
            var titles = merged.Items.OrderBy(x => x.Channel).ThenBy(x => x.Start).Select(x => x.Title);
            Require(string.Join(",", titles) == "A,B,C,D,E,New station", string.Join(",", titles));
            Require(merged.Filled["x"] == 3 && merged.Filled["y"] == 1 && merged.Fixed == 0, "counts");
        });
        yield return ("guide-merge-moves-a-show-only-when-two-guides-agree", () =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            CatalogImporter.GuideItem[] main = [Show("News", 2), Show("Game", 3), Show("Late", 5)];
            string Times(MergedGuide m) => string.Join(",", m.Items.Take(3).Select(x => $"{x.Title}@{(x.Start - Hour(0)).TotalHours}"));
            var one = GuideMerge.Combine(main, [("x", [Show("Game", 3.5)])], now);
            Require(Times(one) == "News@2,Game@3,Late@5", "one guide was enough: " + Times(one));
            var two = GuideMerge.Combine(main, [("x", [Show("Game", 3.5)]), ("y", [Show("GAME", 3.5)])], now);
            Require(Times(two) == "News@2,Game@3.5,Late@5" && two.Fixed == 1, "two guides ignored: " + Times(two));
            var settled = GuideMerge.Combine(main, [("x", [Show("Game", 3.5)]), ("y", [Show("Game", 3.5)]), ("z", [Show("Game", 3)])], now);
            Require(settled.Fixed == 0, "a guide that agrees with the main one was outvoted");
            // Landing on another show means it wasn't the same broadcast.
            var clash = GuideMerge.Combine(main, [("x", [Show("Game", 4.5)]), ("y", [Show("Game", 4.5)])], now);
            Require(clash.Fixed == 0 && Times(clash) == "News@2,Game@3,Late@5", "clash: " + Times(clash));
            // A whole evening an hour late moves together.
            var shift = GuideMerge.Combine([Show("News", 2), Show("Game", 3)], [("x", [Show("News", 3), Show("Game", 4)]), ("y", [Show("News", 3), Show("Game", 4)])], now);
            Require(shift.Fixed == 2, "evening shift: " + shift.Fixed);
        });
        yield return ("backup-guide-matches-stations-by-name-and-carries-on-alone", () => WithStore((store, _) =>
        {
            const string backup = "https://guide.example/backup.xml";
            Provider(store, "s", "Main", List, Main);
            var playlist = Playlist(("cnn.us", "US: CNN HD", "https://tv.example/live/1.ts"), ("17", "TSN 1 FHD", "https://tv.example/live/2.ts"), (null, "US: Comet TV", "https://tv.example/live/3.ts"));
            BackupGuides.AddAsync(store, new("s", "Spare", backup), false, default).GetAwaiter().GetResult();
            var main = Guide([("cnn.us", "CNN"), ("17", "TSN 1")], ("cnn.us", "News", Hour(2), 60));
            var spare = Guide([("CNN.us", "CNN"), ("17", "Fishing"), ("t1", "TSN 1"), ("comet.us", "Comet TV")], ("CNN.us", "Late News", Hour(3), 60), ("17", "Trout", Hour(2), 60), ("t1", "Hockey", Hour(2), 60), ("comet.us", "Space", Hour(2), 60));
            string Current() => string.Join(",", store.Db.Query("SELECT a.title FROM guide_airings a WHERE a.current=1 ORDER BY a.title").Select(r => (string)r["title"]!));
            Update(store, "s", new() { [List] = playlist, [Main] = main, [backup] = spare });
            Require(Current() == "Hockey,Late News,News", "merged: " + Current());
            Require(HealthWarnings.List(store, DateTimeOffset.UtcNow).Count == 0, "warned while all is well");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_stations WHERE guide_key='comet.us'") == 1, "stations only the backup has aren't offered");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_stations WHERE guide_key='17' AND name='Fishing'") == 0, "another guide's number taken for ours");
            // The provider's guide is down: what was known stays, and the backup adds more.
            var later = Guide([("CNN.us", "CNN")], ("CNN.us", "Late News", Hour(3), 60), ("CNN.us", "Morning", Hour(9), 60));
            Update(store, "s", new() { [List] = playlist, [backup] = later });
            Require(Current() == "Hockey,Late News,Morning,News", "alone: " + Current());
            Require(HealthWarnings.List(store, DateTimeOffset.UtcNow).Any(w => w.Text.Contains("backup guide is filling in")), "owner not told");
            // Both down is still a failed update that changes nothing.
            var failed = false;
            try { Update(store, "s", new() { [List] = playlist }); } catch (InvalidOperationException) { failed = true; }
            Require(failed && Current() == "Hockey,Late News,Morning,News", "both down: " + Current());
            var id = store.Db.Scalar<string>("SELECT id FROM backup_guides")!;
            BackupGuides.RemoveAsync(store, id, default).GetAwaiter().GetResult();
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM stream_secrets WHERE reference LIKE '%backup-guide%'") == 0, "link kept after removal");
        }));
        yield return ("guide-warns-days-before-it-runs-out", () => WithStore((store, now) =>
        {
            const long day = 86_400_000;
            Provider(store, "s", "Main", List, Main);
            store.Db.Execute("UPDATE sources SET last_import_ms=?", now);
            void Reach(double days, double usual) => store.Db.Execute("INSERT OR REPLACE INTO guide_health(source_id,through_ms,usual_ms,checked_ms) VALUES('s',?,?,?)", now + (long)(days * day), (long)(usual * day), now);
            string[] Say() => BackupGuides.Warnings(store, DateTimeOffset.FromUnixTimeMilliseconds(now)).Select(w => w.Key).ToArray();
            Reach(6, 7); Require(Say().Length == 0, "healthy");
            Reach(2.5, 7); Require(Say().SequenceEqual(["guide-s-3"]), "three days");
            Reach(1.5, 7); Require(Say().SequenceEqual(["guide-s-2"]), "two days");
            Reach(1.9, 2); Require(Say().Length == 0, "short guide is normal");
            Reach(-1, 7); Require(Say().SequenceEqual(["guide-s-empty"]), "empty");
            Reach(6, 7); store.Db.Execute("UPDATE sources SET last_import_ms=?", now - 4 * day);
            Require(Say().SequenceEqual(["guide-s-old"]), "not updating");
        }));
        yield return ("bookings-follow-a-show-the-guide-moves", () => WithStore((store, _) => StreamBoardTests.Limit(4, () =>
        {
            Provider(store, "s", "Main", List, Main);
            var playlist = Playlist(("cnn", "CNN", "https://tv.example/live/1.ts"));
            void With(params (string Key, string Title, DateTimeOffset Start, int Minutes)[] shows) =>
                Update(store, "s", new() { [List] = playlist, [Main] = Guide([("cnn", "CNN")], shows) });
            With(("cnn", "The Game", Hour(5), 60), ("cnn", "News", Hour(6), 60));
            var game = Book(store, "The Game"); var news = Book(store, "News");
            With(("cnn", "The Game", Hour(5).AddMinutes(30), 90), ("cnn", "News", Hour(7), 60));
            var row = store.Db.Query("SELECT j.*,p.projection_state FROM jobs j JOIN programmes p ON p.id=j.programme_id WHERE j.id=?", game).Single();
            Require((long)row["start_ms"]! == Hour(5).AddMinutes(29).ToUnixTimeMilliseconds() && (long)row["end_ms"]! == Hour(7).AddMinutes(2).ToUnixTimeMilliseconds(), "booking didn't move with its padding");
            Require((string)row["projection_state"]! == "current" && (string)row["state"]! == "scheduled", "booking unusable");
            Require(store.Db.Scalar<long>("SELECT start_ms FROM jobs WHERE id=?", news) == Hour(7).AddMinutes(-1).ToUnixTimeMilliseconds(), "second booking");
            // Gone from the guide, or only on much later: nothing is guessed.
            With(("cnn", "News", Hour(20), 60), ("cnn", "Movie", Hour(5), 60));
            Require(store.Db.Scalar<long>("SELECT start_ms FROM jobs WHERE id=?", news) == Hour(7).AddMinutes(-1).ToUnixTimeMilliseconds(), "moved across the day");
            // The same show twice in a row: each booking keeps to its own one.
            With(("cnn", "Quiz", Hour(8), 30), ("cnn", "Quiz", Hour(8).AddMinutes(30), 30));
            var first = Book(store, "Quiz");
            var other = Book(store, "Quiz", 0, 0);
            With(("cnn", "Quiz", Hour(8).AddMinutes(10), 30), ("cnn", "Quiz", Hour(8).AddMinutes(40), 30));
            Require(store.Db.Scalar<long>("SELECT start_ms FROM jobs WHERE id=?", first) == Hour(8).AddMinutes(9).ToUnixTimeMilliseconds(), "first quiz");
            Require(store.Db.Scalar<long>("SELECT start_ms FROM jobs WHERE id=?", other) == Hour(8).AddMinutes(40).ToUnixTimeMilliseconds(), "second quiz");
        })));
        yield return ("bookings-that-move-stay-within-the-limits", () => WithStore((store, _) => BookingLimitsTests.WithCourtLimit(() =>
        {
            Provider(store, "s", "Main", List, Main);
            string[] keys = ["a", "b", "c"];
            var playlist = Playlist(keys.Select(k => ((string?)k, k.ToUpperInvariant() + " Station", $"https://tv.example/live/{k}.ts")).ToArray());
            void With(params (string Key, string Title, DateTimeOffset Start, int Minutes)[] shows) =>
                Update(store, "s", new() { [List] = playlist, [Main] = Guide(keys.Select(k => (k, k.ToUpperInvariant() + " Station")).ToArray(), shows) });
            long Start(string job) => store.Db.Scalar<long>("SELECT start_ms FROM jobs WHERE id=?", job);
            With(("a", "Judge Fixture", Hour(5), 60), ("b", "Example Court", Hour(5), 60), ("c", "Judge Sample", Hour(6), 60));
            Book(store, "Judge Fixture", 0, 0); Book(store, "Example Court", 0, 0); var third = Book(store, "Judge Sample", 0, 0);
            With(("a", "Judge Fixture", Hour(5), 60), ("b", "Example Court", Hour(5), 60), ("c", "Judge Sample", Hour(5).AddMinutes(30), 60));
            Require(Start(third) == Hour(6).ToUnixTimeMilliseconds(), "a guide change put three court shows over each other");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM booking_moves") == 0, "a move that didn't happen was noted");
            // Room again with the next guide: now it moves.
            With(("a", "Judge Fixture", Hour(5), 60), ("b", "Example Court", Hour(5), 60), ("c", "Judge Sample", Hour(6).AddMinutes(30), 60));
            Require(Start(third) == Hour(6).AddMinutes(30).ToUnixTimeMilliseconds(), "not tried again");
            // Only the extra time is in the way, so only that goes.
            store.Db.Execute("UPDATE jobs SET start_ms=start_ms-300000 WHERE id=?", third);
            With(("a", "Judge Fixture", Hour(5), 60), ("b", "Example Court", Hour(5), 60), ("c", "Judge Sample", Hour(6), 60));
            Require(Start(third) == Hour(6).ToUnixTimeMilliseconds(), "extra time: " + (Start(third) - Hour(6).ToUnixTimeMilliseconds()));
            // A whole evening that moves together keeps every booking.
            With(("a", "Judge Fixture", Hour(6), 60), ("b", "Example Court", Hour(6), 60), ("c", "Judge Sample", Hour(7), 60));
            Require(Start(third) == Hour(7).ToUnixTimeMilliseconds() && store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE start_ms=?", Hour(6).ToUnixTimeMilliseconds()) == 2, "an evening that moved together was split");
        })));
    }
}
