using Dvr.Host;
using static R43Fixture;

internal static class FeedRetestTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        var zone = HomeTime.Zone;
        yield return ("retest-runs-only-2-to-5-am-toronto", () =>
        {
            // 2026-12-24 08:30 UTC is 03:30 in Toronto (EST, UTC-5).
            Require(FeedRetest.IsOvernight(new DateTimeOffset(2026, 12, 24, 8, 30, 0, TimeSpan.Zero), zone), "3:30 am not overnight");
            Require(!FeedRetest.IsOvernight(new DateTimeOffset(2026, 12, 24, 11, 0, 0, TimeSpan.Zero), zone), "6 am overnight");
            Require(!FeedRetest.IsOvernight(new DateTimeOffset(2026, 12, 24, 6, 30, 0, TimeSpan.Zero), zone), "1:30 am overnight");
        });
        yield return ("retest-picks-failing-feeds-once-a-night", () => WithStore((store, now) =>
        {
            foreach (var id in new[] { "bad", "good", "flaky", "off" })
                store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES(?,'s',?,?,'x',?)", id, id, id, id == "off" ? 0 : 1);
            void Sample(string ch, string rec, long ago, string? error) => store.Db.Execute(
                "INSERT INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error) VALUES(?,0,?,?,60,?)", rec, ch, now - ago, error);
            Sample("bad", "r1", 1000, "source-closed");
            Sample("good", "r2", 1000, null); Sample("good", "r3", 2000, "source-closed");
            Sample("flaky", "r4", 1000, null); Sample("flaky", "r5", 2000, "source-empty"); Sample("flaky", "r6", 3000, "source-empty");
            Sample("off", "r7", 1000, "source-closed");
            var weak = FeedRetest.Weak(store, now).Order().ToArray();
            Require(weak.SequenceEqual(new[] { "bad", "flaky" }), "weak: " + string.Join(",", weak));
            FeedRetest.Save(store, "bad", new(FeedProbeOutcome.Alive, "feed-ok"));
            Require(!FeedRetest.Weak(store, now).Contains("bad"), "re-tested twice in one night");
        }));
        yield return ("retest-waits-for-quiet", () => WithStore((store, now) =>
        {
            Require(FeedRetest.Quiet(store, now), "empty store not quiet");
            Job(store, "soon", "c", now + 10 * 60_000, now + 70 * 60_000);
            Require(!FeedRetest.Quiet(store, now), "booking in 10 min ignored");
        }));
    }
}
