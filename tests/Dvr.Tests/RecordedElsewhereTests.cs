using Dvr.Host;
using static R43Fixture;

internal static class RecordedElsewhereTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases() => [("series-skips-an-episode-recorded-on-another-channel", RecordedElsewhere)];

    private static void RecordedElsewhere() => BookingLimitsTests.WithLimit(4, () => WithStore((store, now) =>
    {
        SeedSource(store, "s", "P", [("a", "a", "One"), ("b", "b", "Two")], [("b", "Drama", 30, 30, "dd_progid:EP1.1"),
            ("a", "Drama", 120, 30, "dd_progid:EP1.1"), ("a", "Drama", 240, 30, "dd_progid:EP1.2")], DateTimeOffset.FromUnixTimeMilliseconds(now));
        var watch = SeriesStationTests.Ready(store, now);
        Require(ExtraTimeTests.Book(store, "Drama", "b", 0, 0) is null, "not booked by hand");
        store.Db.Execute("UPDATE jobs SET state='complete'"); store.Db.Execute("UPDATE recordings SET status='complete',has_media=1");
        var airing = store.Db.Scalar<string>("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.guide_key='a' ORDER BY a.start_ms LIMIT 1")!;
        var rule = watch.Follow("u", new FollowSeries(airing, "a"));
        string Booked()
        {
            watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            return string.Join(",", store.Db.Query("SELECT p.episode_key FROM jobs j JOIN programmes p ON p.id=j.programme_id WHERE j.state='scheduled' ORDER BY j.start_ms").Select(r => ((string)r["episode_key"]!)[^1]));
        }
        Require(Booked() == "2", "an episode that is already recorded was booked again: " + Booked());
        // A recording that went wrong isn't one we have.
        store.Db.Execute("INSERT INTO recording_checks(recording_id,code,checked_ms) SELECT id,?,1 FROM recordings WHERE status='complete'", ShowCheck.Short);
        Require(Booked() == "1,2", "a broken recording kept the good showing from being booked: " + Booked());
    }));
}
