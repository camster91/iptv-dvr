using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class RecordButtonTests
{
    private static JsonElement Press(DvrStore store, RecordRequest request)
    {
        var (readiness, intents) = ExtraTimeTests.Services(store);
        return JsonSerializer.SerializeToElement(RecordButton.PressAsync(store, readiness, intents, "u", request, default).GetAwaiter().GetResult());
    }

    private static string? Refusal(DvrStore store, RecordRequest request)
    {
        try { Press(store, request); return null; }
        catch (FindException refusal) { return refusal.Code; }
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("record-button-needs-nothing-but-the-show", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("hd", "a", "One HD"), ("sd", "a", "One"), ("b", "b", "Two"), ("off", "c", "Off")],
                [("a", "Judge", 60, 30, null), ("b", "News", 70, 30, null), ("b", "Live", -10, 60, null), ("c", "Hidden", 300, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            SeriesStationTests.Ready(store, now);
            store.Db.Execute("UPDATE channels SET enabled=0 WHERE id='off'");
            var judge = new RecordRequest(ExtraTimeTests.Airing(store, "Judge"));
            var first = Press(store, judge);
            Require(first.GetProperty("state").GetString() == "scheduled" && ExtraTimeTests.Times(store, "Judge", now) == "59-93", ExtraTimeTests.Times(store, "Judge", now));
            Require(Press(store, judge).GetProperty("jobId").GetString() == first.GetProperty("jobId").GetString(), "pressing it twice booked it twice");
            // It overlaps and there is one stream. The reason comes back, and nothing changed.
            Require(Refusal(store, new(ExtraTimeTests.Airing(store, "News"))) == BookingLimits.TooMany, "clash");
            // On now: the rest is recorded, no questions asked.
            Require(Press(store, new(ExtraTimeTests.Airing(store, "Live"), MinutesAfter: 0)).GetProperty("channel").GetString() == "Two", "a show that is on now wasn't booked");
            // Picking a channel that was switched off is saying that it may be used.
            Press(store, new(ExtraTimeTests.Airing(store, "Hidden"), "off", 0, 60));
            Require(ExtraTimeTests.Times(store, "Hidden", now) == "300-390" && store.Db.Scalar<long>("SELECT enabled FROM channels WHERE id='off'") == 1, "the chosen channel or times weren't used");
            Require(Refusal(store, new("nothing")) == "recording-selection-not-found" && Refusal(store, judge with { MinutesAfter = 61 }) == "recording-times-invalid", "nonsense was accepted");
        }));
        yield return ("record-button-lets-the-owner-choose-which-show-goes", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("a", "a", "One"), ("b", "b", "Two"), ("c", "c", "Three")],
                [("a", "Quiz", 60, 30, "dd_progid:EP1.1"), ("a", "Quiz", 300, 30, "dd_progid:EP1.1"), ("b", "Film", 60, 30, null), ("c", "Match", 60, 30, null), ("a", "Later", 600, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var watch = SeriesStationTests.Ready(store, now);
            var rule = watch.Follow("u", new FollowSeries(ExtraTimeTests.Airing(store, "Quiz"), "a"));
            watch.Edit("u", rule.Id, new EditSubscription("auto", rule.Version, 0, 0));
            void Check() => watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Check();
            string Booked() => string.Join(" ", store.Db.Query("SELECT title,start_ms FROM jobs WHERE state IN ('scheduled','recording') ORDER BY start_ms,title").Select(r => $"{r["title"]}@{((long)r["start_ms"]! - now) / 60_000}"));
            Require(Booked() == "Quiz@60", "first: " + Booked());
            Press(store, new(ExtraTimeTests.Airing(store, "Later"), null, 0, 0));
            var film = new RecordRequest(ExtraTimeTests.Airing(store, "Film"), null, 0, 0);
            Require(Refusal(store, film) == BookingLimits.TooMany, "a show gave way without being asked");
            // Only what stands in the way is offered.
            var offered = RecordButton.InTheWay(store, film.AiringId, film.MinutesBefore, film.MinutesAfter);
            Require(offered is [{ Title: "Quiz" }], "offered: " + string.Join(",", offered.Select(x => x.Title)));
            var later = store.Db.Scalar<string>("SELECT id FROM jobs WHERE title='Later'")!;
            foreach (var wrong in new[] { later, "nothing" }) Require(Refusal(store, film with { InsteadOf = wrong }) == "booking-not-in-the-way" && Booked() == "Quiz@60 Later@600", "took out something else: " + wrong);
            // What can't be booked after all costs nothing.
            Require(Refusal(store, film with { FeedId = "nothing", InsteadOf = offered[0].Id }) is not null && Booked() == "Quiz@60 Later@600", "the other show is gone for nothing: " + Booked());
            Press(store, film with { InsteadOf = offered[0].Id });
            Require(Booked() == "Film@60 Later@600", "instead: " + Booked());
            // The followed series finds its own later showing, and doesn't take the place back.
            Check();
            Require(Booked() == "Film@60 Quiz@300 Later@600", "the series lost its episode: " + Booked());
            // What records right now is never stopped for another show.
            var match = new RecordRequest(ExtraTimeTests.Airing(store, "Match"), null, 0, 0);
            var busy = store.Db.Scalar<string>("SELECT id FROM jobs WHERE title='Film'")!;
            store.Db.Execute("UPDATE jobs SET state='recording' WHERE id=?", busy);
            Require(RecordButton.InTheWay(store, match.AiringId, 0, 0).Count == 0 && Refusal(store, match with { InsteadOf = busy }) == "booking-not-in-the-way", "a running recording could be thrown out");
        }));
        yield return ("record-button-gives-late-shows-their-time", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("a", "a", "One")], [("a", "Hockey", 60, 60, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            SeriesStationTests.Ready(store, now);
            foreach (var game in new[] { "g1", "g2" }) store.Db.Execute("INSERT INTO padding_samples(job_id,title_fold,overrun_seconds,observed_ms) VALUES(?,'hockey',1200,?)", game, now);
            Press(store, new(ExtraTimeTests.Airing(store, "Hockey")));
            Require(ExtraTimeTests.Times(store, "Hockey", now) == "59-141", ExtraTimeTests.Times(store, "Hockey", now));
        }));
    }
}
