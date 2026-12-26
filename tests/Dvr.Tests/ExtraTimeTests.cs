using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class ExtraTimeTests
{
    private const long Minute = 60_000;

    internal static (RecordingReadinessService Readiness, RecordingIntentService Intents) Services(DvrStore store)
    {
        var storage = new ReadOnlyStorageObservation(store);
        var readiness = new RecordingReadinessService(store, new FindService(store), storage);
        return (readiness, new RecordingIntentService(store, readiness, storage, new SchedulingService(store)));
    }

    internal static string Airing(DvrStore store, string title) => store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE title=? ORDER BY start_ms LIMIT 1", title)!;

    // Books like the web page does. Returns the reason when it is refused.
    internal static string? Book(DvrStore store, string title, string feed, int before, int after)
    {
        var (readiness, intents) = Services(store);
        var airing = Airing(store, title);
        var review = readiness.Review(new RecordingReadinessRequest(airing, feed, before, after, false, true, false), default);
        if (!review.ConfirmationAllowed) return string.Join(",", review.Blockers);
        var reply = intents.CommitAsync("u", new RecordingIntentRequest(Guid.NewGuid().ToString("D"), airing, feed, review.CatalogueVersion, review.SettingsVersion, false, true, false, before, after), default).GetAwaiter().GetResult();
        return reply.Status == 201 ? null : reply.Payload;
    }

    internal static string Times(DvrStore store, string title, long now) => store.Db.Query("SELECT start_ms,end_ms FROM jobs WHERE title=? AND state IN ('scheduled','recording')", title)
        .Select(r => $"{((long)r["start_ms"]! - now) / Minute}-{((long)r["end_ms"]! - now) / Minute}").SingleOrDefault() ?? "none";

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("extra-time-gives-way-to-the-next-show", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("a", "a", "One"), ("b", "b", "Two"), ("c", "c", "Three")],
                [("a", "Early", 60, 60, null), ("b", "Late", 120, 60, null), ("c", "Between", 90, 60, null), ("c", "Before", 30, 28, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            SeriesStationTests.Ready(store, now);
            Require(Book(store, "Early", "a", 60, 180) is null && Times(store, "Early", now) == "59-123", "alone: " + Times(store, "Early", now));
            Require(Book(store, "Late", "b", 60, 180) is null, "a show right after the first was refused because of the extra time");
            Require(Times(store, "Early", now) == "59-120" && Times(store, "Late", now) == "120-183", $"after: {Times(store, "Early", now)} {Times(store, "Late", now)}");
            // Two minutes apart: both extra times share the gap between the shows.
            Require(Book(store, "Before", "c", 60, 300) is null && Times(store, "Before", now) == "29-60", "before: " + Times(store, "Before", now) + " " + Times(store, "Early", now));
            Require(Book(store, "Between", "c", 0, 0) == BookingLimits.TooMany, "shows that really overlap both fit on one stream");
            Require(Times(store, "Early", now) == "60-120" && Times(store, "Late", now) == "120-183", "a refused booking changed the others");
        }));
        yield return ("extra-time-is-kept-when-there-are-streams-left", () => BookingLimitsTests.WithLimit(2, () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("a", "a", "One"), ("b", "b", "Two")], [("a", "Early", 60, 60, null), ("b", "Late", 120, 60, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            SeriesStationTests.Ready(store, now);
            Require(Book(store, "Early", "a", 60, 180) is null && Book(store, "Late", "b", 60, 180) is null, "refused");
            Require(Times(store, "Early", now) == "59-123" && Times(store, "Late", now) == "119-183", "extra time was given up for nothing");
        })));
        yield return ("a-cancelled-booking-can-be-made-again", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("a", "a", "One")], [("a", "Show", 60, 60, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            SeriesStationTests.Ready(store, now);
            Require(Book(store, "Show", "a", 0, 0) is null, "not booked");
            var job = store.Db.Scalar<string>("SELECT id FROM jobs")!;
            new RecordingLibraryCommands(store).BrowserCancel(job);
            Require(Times(store, "Show", now) == "none", "not cancelled");
            var again = Book(store, "Show", "a", 60, 60);
            Require(again is null && Times(store, "Show", now) == "59-121", "couldn't book it again: " + again);
            Require(store.Db.Scalar<string>("SELECT status||capture_phase FROM recordings WHERE finished_ms IS NULL") == "growingscheduled", "its recording is still cancelled");
            new RecordingLibraryCommands(store).BrowserCancel(job);
            // Once something was recorded, the same booking isn't used again.
            store.Db.Execute("UPDATE recordings SET has_media=1");
            Require(Book(store, "Show", "a", 0, 0) is not null, "an old recording was overwritten");
        }));
        yield return ("extra-time-default-is-minutes-and-reaches-rules-that-use-it", () => WithStore((store, now) =>
        {
            Require(ExtraTime.Seconds(store) == (60, 180), "defaults " + ExtraTime.Seconds(store));
            foreach (var (id, before, after) in new[] { ("default", 60, 180), ("own", 0, 600) })
                store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version,pre_seconds,post_seconds) VALUES(?,'u',1,'g','c',?,?,'auto',1,?,?)", id, id, id, before, after);
            var old = ExtraTime.Seconds(store);
            AppSettings.Save(store.StateRoot, store.MediaRoot, new Dictionary<string, JsonElement> { ["MinutesBefore"] = JsonSerializer.SerializeToElement(2), ["MinutesAfter"] = JsonSerializer.SerializeToElement(10) });
            Require(ExtraTime.Seconds(store) == (120, 600), "saved " + ExtraTime.Seconds(store));
            ExtraTime.DefaultChanged(store, old, ExtraTime.Seconds(store));
            string Rule(string id) => store.Db.Scalar<string>("SELECT pre_seconds||'-'||post_seconds FROM series_subscriptions WHERE id=?", id)!;
            Require(Rule("default") == "120-600" && Rule("own") == "0-600", $"{Rule("default")} {Rule("own")}");
        }));
    }
}
