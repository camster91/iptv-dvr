using System.Diagnostics;
using Dvr.Host;
using static R43Fixture;

// Reading goes on while something big is being saved, such as a guide update.
internal static class DatabaseReadingTests
{
    // Runs the check on another thread while a save is halfway.
    private static void WhileSaving(DvrStore store, Action check)
    {
        using var halfway = new ManualResetEventSlim(); using var done = new ManualResetEventSlim();
        var save = Task.Run(() => store.Db.Transaction(() =>
        {
            store.Db.Execute("UPDATE sources SET name='New name',version=version+1");
            halfway.Set(); done.Wait(TimeSpan.FromSeconds(30));
        }));
        halfway.Wait();
        try { Require(Task.Run(check).Wait(TimeSpan.FromSeconds(10)), "it waited for the save"); }
        finally { done.Set(); save.Wait(); }
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("searching, reviewing and status don't wait for a guide being saved", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            SeedSource(store, "s", "Old name", [("feed", "one", "Station One")], [("one", "Judge's Show", 60, 30, "e1"), ("one", "Other", 90, 30, null)], at);
            var find = new FindService(store);
            var readiness = new RecordingReadinessService(store, find, new ReadOnlyStorageObservation(store));
            WhileSaving(store, () =>
            {
                Require(find.Guide(BigGuideSpeed.Query(), "u").Items.Single().SourceName == "Old name", "the guide showed a half-saved change");
                var group = find.Groups(BigGuideSpeed.Query(("search", "judges show"))).Items.Single();
                var airing = find.Airings(group.Id, BigGuideSpeed.Query()).Items.Single();
                Require(find.Feeds(airing.Id, BigGuideSpeed.Query()).Items.Single().Id == "feed", "no channel");
                Require(readiness.Review(new RecordingReadinessRequest(airing.Id, "feed", 0, 0, true, true, true), default).AiringId == airing.Id, "no review");
                ControlReadModels.Activity(store);
                Require(store.Db.Scalar<string>("SELECT name FROM sources") == "Old name", "a single question saw a half-saved change");
                Require(!store.Db.TryExecute("DELETE FROM sources"), "a small write didn't step aside");
            });
            Require(find.Guide(BigGuideSpeed.Query(), "u").Items.Single().SourceName == "New name", "the saved change doesn't show");
        }));
        yield return ("reading can't change anything, and inside a save it sees that save", () => WithStore((store, now) =>
        {
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Old',1)");
            var refused = false;
            store.Db.Read(() => { try { store.Db.Execute("DELETE FROM sources"); } catch (InvalidOperationException) { refused = true; } return 0; });
            Require(refused && store.Db.Scalar<long>("SELECT COUNT(*) FROM sources") == 1, "a read could write");
            store.Db.Transaction(() =>
            {
                store.Db.Execute("UPDATE sources SET name='Mine'");
                Require(store.Db.Read(() => store.Db.Scalar<string>("SELECT name FROM sources")) == "Mine", "own change not seen");
                store.Db.Execute("UPDATE sources SET name='Mine too'");
            });
            Require(!store.Db.IsInTransaction && store.Db.Scalar<string>("SELECT name FROM sources") == "Mine too", "the save was cut short");
            // One moment in time, also when someone saves in between.
            store.Db.Read(() =>
            {
                Require(store.Db.IsInTransaction && store.Db.Scalar<string>("SELECT name FROM sources") == "Mine too", "wrong name");
                Task.Run(() => store.Db.Execute("UPDATE sources SET name='Later'")).Wait();
                Require(store.Db.Scalar<string>("SELECT name FROM sources") == "Mine too", "the picture changed halfway");
                return 0;
            });
            Require(store.Db.Scalar<string>("SELECT name FROM sources") == "Later", "the later change is missing");
        }));
        yield return ("search finds shows by title and by station, each once", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "Provider", [("a", "one", "Court Station"), ("a2", "one", "Court Station HD"), ("b", "two", "Other Station")],
                [("one", "Court Case", 60, 30, null), ("one", "News", 90, 30, null), ("two", "News", 60, 30, null), ("two", "Garden Hour", 120, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var find = new FindService(store);
            string Found(string search) => string.Join(",", find.Groups(BigGuideSpeed.Query(("search", search))).Items.Select(x => x.Title + x.AiringCount).Order());
            Require(Found("court") == "Court Case1,News1", "court: " + Found("court"));
            Require(Found("NEWS") == "News2", "news: " + Found("NEWS"));
            Require(Found("") == "Court Case1,Garden Hour1,News2", "all: " + Found(""));
            Require(Found("nothing like it") == "", "something was made up");
        }));
        yield return ("a stuck database is still noticed although reading goes on", () => WithStore((store, now) => WhileSaving(store, () =>
        {
            var ping = Task.Run(store.Db.Ping);
            Require(!ping.Wait(300), "the check answered although the database is held");
        })));
        yield return ("saved changes move into the database by themselves", () => WithStore((store, now) =>
        {
            var file = Path.Combine(store.StateRoot, "dvr.sqlite3");
            store.Db.Execute("CREATE TABLE filler(x TEXT)");
            store.Db.Transaction(() => { for (var i = 0; i < 3000; i++) store.Db.Execute("INSERT INTO filler VALUES(?)", new string('x', 4000)); });
            var wait = Stopwatch.StartNew();
            while (new FileInfo(file).Length < 8_000_000 && wait.ElapsedMilliseconds < 10_000) Thread.Sleep(50);
            Require(new FileInfo(file).Length >= 8_000_000, "nothing was moved");
        }));
    }
}
