using Dvr.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using static R43Fixture;

internal static class TimeBlocksTests
{
    private const string Plain = "#EXTM3U\n#EXTINF:-1 tvg-id=\"\",US: Local Sports (A)\nhttps://synthetic.invalid/one.ts\n#EXTINF:-1 tvg-id=\"has.ca\",Has Guide\nhttps://synthetic.invalid/two.ts\n";
    private const string Named = "#EXTM3U\n#EXTINF:-1 tvg-id=\"local.us\",US: Local Sports (A)\nhttps://synthetic.invalid/one.ts\n#EXTINF:-1 tvg-id=\"has.ca\",Has Guide\nhttps://synthetic.invalid/two.ts\n";

    // The same steps as a real guide update, blocks included.
    private static void Update(DvrStore store, string m3u, DateTimeOffset at, params string[] listed)
    {
        var plan = FeedIdentity.Prepare(store, "s", CatalogImporter.ParseM3u(m3u).ToArray(), default);
        var guide = listed.Select(key => new CatalogImporter.GuideItem(key, "Real show", at.AddHours(1), at.AddHours(2), null, "tv")).ToArray();
        var staged = GuideCatalog.Stage(TimeBlocks.AddTo(store.Db, "s", plan, guide, at.ToUnixTimeMilliseconds()), default);
        store.Db.Transaction(() =>
        {
            FeedIdentity.Publish(store, "s", plan, default);
            GuideCatalog.Publish(store.Db, "s", plan, staged, at.ToUnixTimeMilliseconds(), default);
            TimeBlocks.Retire(store.Db, "s", at.ToUnixTimeMilliseconds());
            GuideCollisionGuard.Rebuild(store.Db, "s", plan.Generation, default);
            store.Db.Execute("UPDATE sources SET catalog_generation=?,last_import_ms=? WHERE id='s'", plan.Generation, at.ToUnixTimeMilliseconds());
        });
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("time-blocks-cover-the-day-on-even-hours-through-clock-changes", () =>
        {
            foreach (var day in new[] { "2026-01-15", "2026-03-08", "2026-11-01" })
            {
                var from = DateTimeOffset.Parse(day + "T05:30:00Z").ToUnixTimeMilliseconds();
                var blocks = TimeBlocks.Between(from, from + 86_400_000);
                Require(blocks[0].StartMs <= from && blocks[^1].EndMs >= from + 86_400_000, day + " not covered");
                Require(blocks.Zip(blocks.Skip(1)).All(x => x.First.EndMs == x.Second.StartMs), day + " has gaps");
                var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Toronto");
                Require(blocks.Count(b => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(b.StartMs), zone).Hour % 2 != 0) == 0, day + " starts on odd hours");
            }
        });
        yield return ("time-blocks-show-in-all-channels-and-can-be-booked", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
            Update(store, Plain, at, "has.ca");
            var channel = store.Db.Scalar<string>("SELECT id FROM channels WHERE name LIKE '%Local Sports%'")!;
            var find = new FindService(store);
            var page = find.Guide(new QueryCollection(new Dictionary<string, StringValues> { ["listings"] = "all" }), "u");
            var row = page.Items.Single(x => x.Name.Contains("Local Sports"));
            Require(row.Programmes.Count > 0 && row.Programmes.All(p => p.TimeBlock) && row.DirectFeedId == channel, "no blocks shown");
            Require(row.Programmes[0].Title == "Local Sports – time block", "title: " + row.Programmes[0].Title);
            Require(!page.Items.Single(x => x.Name == "Has Guide").Programmes.Any(p => p.TimeBlock), "a channel with listings got blocks");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_blocks") == 0, "showing blocks must not store anything");
            var airing = TimeBlocks.OpenAsync(store, channel, row.Programmes[1].StartUtcMs, default).GetAwaiter().GetResult();
            var readiness = new RecordingReadinessService(store, new FindService(store), new ReadOnlyStorageObservation(store));
            var blockers = readiness.Review(new RecordingReadinessRequest(airing, channel, 0, 0, true, true, false), default).Blockers;
            Require(blockers.All(b => b.StartsWith("storage")), "not bookable: " + string.Join(",", blockers));
            Require(GuideMatchTests.Code(() => TimeBlocks.OpenAsync(store, channel, row.Programmes[1].StartUtcMs + 60_000, default).GetAwaiter().GetResult()) == "time-block-invalid", "an odd time was accepted");
            var guided = store.Db.Scalar<string>("SELECT id FROM channels WHERE name='Has Guide'")!;
            Require(GuideMatchTests.Code(() => TimeBlocks.OpenAsync(store, guided, row.Programmes[1].StartUtcMs, default).GetAwaiter().GetResult()) == "channel-has-listings", "blocks replaced real listings");
        }));
        yield return ("time-blocks-booking-survives-updates-even-when-listings-arrive", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
            Update(store, Plain, at, "has.ca");
            var channel = store.Db.Scalar<string>("SELECT id FROM channels WHERE name LIKE '%Local Sports%'")!;
            var block = TimeBlocks.Between(now, now + 86_400_000)[2];
            var airing = TimeBlocks.OpenAsync(store, channel, block.StartMs, default).GetAwaiter().GetResult();
            var programme = store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, channel, airing));
            Job(store, "j", channel, block.StartMs, block.EndMs, programme: programme);
            void StillRecordable(string when) => Require(store.SnapshotChannelStreamAsync(channel, default, programme).GetAwaiter().GetResult().EndsWith("one.ts"), when);
            Update(store, Plain, at, "has.ca");
            StillRecordable("plain update");
            Update(store, Named, at, "has.ca", "local.us");
            StillRecordable("the provider added listings while a block was booked");
            store.Db.Execute("UPDATE jobs SET state='complete'");
            Update(store, Named, at, "has.ca", "local.us");
            Update(store, Named, at, "has.ca", "local.us");
            Require(store.Db.Scalar<string>("SELECT guide_key FROM channels WHERE id=?", channel) == "local.us" && store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_blocks") == 0,
                "real listings should take over once nothing is booked");
        }));
        yield return ("time-blocks-booking-outlasts-a-match-that-is-waiting", () => WithStore((store, now) =>
        {
            foreach (var playlist in new[] { Plain, Named })
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
                foreach (var table in new[] { "sources", "jobs", "recordings", "channels", "feed_identity_aliases", "guide_blocks", "guide_match_choices", "guide_stations" }) store.Db.Execute("DELETE FROM " + table);
                store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
                Update(store, playlist, at, "has.ca");
                var channel = store.Db.Scalar<string>("SELECT id FROM channels WHERE name LIKE '%Local Sports%'")!;
                GuideMatch.SaveStations(store.Db, "s", [new("sports.us", "Local Sports")], default);
                Require(!GuideMatch.AcceptAsync(store, channel, "sports.us", default).GetAwaiter().GetResult(), "listings shouldn't be here yet");
                var block = TimeBlocks.Between(now, now + 86_400_000)[2];
                var airing = TimeBlocks.OpenAsync(store, channel, block.StartMs, default).GetAwaiter().GetResult();
                var programme = store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, channel, airing));
                Job(store, "j", channel, block.StartMs, block.EndMs, programme: programme);
                Update(store, playlist, at, "has.ca", "sports.us");
                Require(store.SnapshotChannelStreamAsync(channel, default, programme).GetAwaiter().GetResult().EndsWith("one.ts"), "booking lost");
                store.Db.Execute("UPDATE jobs SET state='complete'");
                Update(store, playlist, at, "has.ca", "sports.us");
                Require(store.Db.Scalar<string>("SELECT guide_key FROM channels WHERE id=?", channel) == "sports.us", "the match should apply once nothing is booked");
            }
        }));
        yield return ("time-blocks-booking-survives-when-the-same-guide-key-fills-in", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
            Update(store, Named, at, "has.ca");
            var channel = store.Db.Scalar<string>("SELECT id FROM channels WHERE name LIKE '%Local Sports%'")!;
            var block = TimeBlocks.Between(now, now + 86_400_000)[2];
            var airing = TimeBlocks.OpenAsync(store, channel, block.StartMs, default).GetAwaiter().GetResult();
            var programme = store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, channel, airing));
            Job(store, "j", channel, block.StartMs, block.EndMs, programme: programme);
            Update(store, Named, at, "has.ca", "local.us");
            Require(store.SnapshotChannelStreamAsync(channel, default, programme).GetAwaiter().GetResult().EndsWith("one.ts"), "booking lost");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.guide_key='local.us' AND a.current=1") == 2, "only the booked block should stay beside the real listing");
            store.Db.Execute("UPDATE jobs SET state='cancelled'");
            Update(store, Named, at, "has.ca", "local.us");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_blocks") == 0, "blocks not retired");
        }));
    }
}
