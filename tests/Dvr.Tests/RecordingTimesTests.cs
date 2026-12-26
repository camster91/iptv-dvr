using Dvr.Host;
using static R43Fixture;

internal static class RecordingTimesTests
{
    private const long Minute = 60_000;

    private static string? Refusal(Action work)
    {
        try { work(); return null; }
        catch (FindException refusal) { return refusal.Code; }
    }

    private static void Shows(DvrStore store, long now)
    {
        SeedSource(store, "s", "P", [("a", "a", "One"), ("b", "b", "Two")], [("a", "Game", -30, 60, null), ("b", "News", 40, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
        SeriesStationTests.Ready(store, now);
        foreach (var (feed, title) in new[] { ("a", "Game"), ("b", "News") }) store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, feed, ExtraTimeTests.Airing(store, title)));
        string Programme(string title) => store.Db.Scalar<string>("SELECT id FROM programmes WHERE title=?", title)!;
        Job(store, "game", "a", now - 31 * Minute, now + 33 * Minute, "recording", Programme("Game"), "Game");
        Job(store, "news", "b", now + 39 * Minute, now + 73 * Minute, "scheduled", Programme("News"), "News");
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("times-stop-ends-the-recording-and-keeps-it", () => WithStore((store, now) =>
        {
            Shows(store, now);
            Require(Refusal(() => RecordingTimes.Stop(store, "news", now)) == "recording-not-running", "stopped a booking that isn't running");
            Require(Refusal(() => RecordingTimes.Stop(store, "nothing", now)) == "job-not-found", "stopped nothing");
            RecordingTimes.Stop(store, "game", now);
            Require(store.Db.Scalar<long>("SELECT end_ms FROM jobs WHERE id='game'") == now, "still going on");
            Require(!RecordingTimes.RunsLate(store.Db, "game", 5 * Minute, now + 35 * Minute), "a stopped recording was made longer");
            // Half a show because the owner stopped it is not a failure to repair.
            store.Db.Execute("UPDATE jobs SET state='failed' WHERE id='game'");
            store.Db.Execute("UPDATE recordings SET status='failed' WHERE job_id='game'");
            Require(!Redo.Wanting(store, now + 60 * Minute).Contains("r-game"), "a stopped recording would be made again");
            store.Db.Execute("DELETE FROM stopped_recordings");
            Require(Redo.Wanting(store, now + 60 * Minute).Contains("r-game"), "the check above proves nothing");
        }));
        yield return ("times-can-be-changed-before-and-during", () => WithStore((store, now) =>
        {
            Shows(store, now);
            RecordingTimes.Change(store, "news", new(10, 20), now);
            Require(ExtraTimeTests.Times(store, "News", now) == "30-90" && ExtraTimeTests.Times(store, "Game", now) == "-31-30", "news " + ExtraTimeTests.Times(store, "News", now)); // the game gives up its extra time
            RecordingTimes.Change(store, "news", new(0, 0), now);
            Require(ExtraTimeTests.Times(store, "News", now) == "40-70", "news " + ExtraTimeTests.Times(store, "News", now));
            RecordingTimes.Change(store, "game", new(30, 60), now);
            Require(ExtraTimeTests.Times(store, "Game", now) == "-31-40", "game " + ExtraTimeTests.Times(store, "Game", now)); // up to the next show
            Require(Refusal(() => RecordingTimes.Change(store, "game", new(0, 500), now)) == "recording-times-invalid", "500 minutes accepted");
            store.Db.Execute("UPDATE jobs SET state='complete' WHERE id='game'");
            Require(Refusal(() => RecordingTimes.Change(store, "game", new(0, 5), now)) == "recording-times-fixed", "a finished recording was changed");
        }));
        yield return ("times-follow-a-show-that-runs-late", () => WithStore((store, now) =>
        {
            Shows(store, now);
            SmartPadding.Observe(store, now);
            store.Db.Execute("UPDATE guide_airings SET end_ms=end_ms+? WHERE title='Game'", 5 * Minute);
            SmartPadding.Observe(store, now);
            Require(ExtraTimeTests.Times(store, "Game", now) == "-31-38", "game " + ExtraTimeTests.Times(store, "Game", now));
            SmartPadding.Observe(store, now);
            Require(ExtraTimeTests.Times(store, "Game", now) == "-31-38", "the same news made it longer twice");
        }));
        yield return ("times-running-recording-sees-its-new-end", () => WithStore((store, now) =>
        {
            Shows(store, now);
            using var end = new RecordingEnd(store.Db, "game", now + 33 * Minute);
            Require(!end.Over.IsCancellationRequested && end > DateTimeOffset.UtcNow, "over at once");
            var waiting = end.Wait(TimeSpan.FromMinutes(5), default);
            RecordingTimes.Stop(store, "game", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Require(waiting.Wait(TimeSpan.FromSeconds(10)) && end.Over.IsCancellationRequested, "it didn't notice the stop");
            Require(end <= DateTimeOffset.UtcNow, "the end didn't move");
        }));
    }
}
