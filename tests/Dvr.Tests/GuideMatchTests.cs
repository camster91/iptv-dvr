using System.Text;
using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class GuideMatchTests
{
    private static readonly GuideMatch.Index Guide = new(new GuideMatch.Station[]
    {
        new("TSN1.ca", "TSN 1"), new("TSN2.ca", "TSN 2"), new("CNN.us", "CNN"), new("CNN.uk", "CNN"),
        new("WZVN-DT.us", "ABC (WZVN) Fort Myers, FL"), new("FoodNetwork.ca", "Food Network Canada"), new("FoodNetwork.ca", "104"),
        new("DiscoveryWest.us", "Discovery Channel West"), new("AE.us", "A&E")
    });

    private static GuideMatch.Suggestion? Best(string name, string? number = null) => Guide.Suggest(new("c", name, number)).FirstOrDefault();

    // Republishes a source the way a guide update does, keeping the same channels.
    internal static void Update(DvrStore store, string sourceId, string m3u, IEnumerable<CatalogImporter.GuideItem> guide, DateTimeOffset now)
    {
        var plan = FeedIdentity.Prepare(store, sourceId, CatalogImporter.ParseM3u(m3u).ToArray(), default);
        var staged = GuideCatalog.Stage(guide, default);
        store.Db.Transaction(() =>
        {
            FeedIdentity.Publish(store, sourceId, plan, default);
            GuideCatalog.Publish(store.Db, sourceId, plan, staged, now.ToUnixTimeMilliseconds(), default);
            GuideCollisionGuard.Rebuild(store.Db, sourceId, plan.Generation, default);
            store.Db.Execute("UPDATE sources SET catalog_generation=?,last_import_ms=? WHERE id=?", plan.Generation, now.ToUnixTimeMilliseconds(), sourceId);
        });
    }

    internal static string Code(Action action)
    {
        try { action(); return "ok"; }
        catch (FindException exception) { return exception.Code; }
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("guide-match-same-name-ignores-country-and-quality", () =>
        {
            var best = Best("CA: TSN1 HD (A)");
            Require(best is { Key: "TSN1.ca", Sure: true, Reason: "same name" }, "got " + best);
            Require(Best("A&E 4K") is { Key: "AE.us", Sure: true }, "ampersand name");
        });
        yield return ("guide-match-never-mixes-up-numbered-channels", () =>
        {
            Require(Best("TSN 5") is null, "TSN 5 was offered another TSN channel");
            Require(Best("Discovery East") is null, "an east feed was offered the west listing");
        });
        yield return ("guide-match-country-decides-between-same-names", () =>
        {
            Require(Best("UK: CNN") is { Key: "CNN.uk", Sure: true }, "UK channel should get the UK listing");
            Require(Best("CNN") is { Sure: false }, "without a country two listings fit, so it isn't certain");
        });
        yield return ("guide-match-uses-the-call-sign", () =>
            Require(Best("US: abc 7 (WZVN) Fort Myers (A)") is { Key: "WZVN-DT.us", Reason: "same call sign", Sure: true }, "call sign not used"));
        yield return ("guide-match-number-needs-a-shared-word-and-review", () =>
        {
            Require(Best("Food TV", "104") is { Key: "FoodNetwork.ca", Reason: "same channel number", Sure: false }, "number match");
            Require(Best("Sports Central", "104") is null, "a number alone must not match");
        });
        yield return ("guide-match-reads-guide-channels-and-numbers", () =>
        {
            var stations = new GuideMatch.Stations();
            var xml = "<tv><channel id=\"a\"><display-name>Alpha</display-name><display-name>12</display-name></channel><channel id=\"empty\"><display-name>Empty</display-name></channel>"
                + "<programme channel=\"a\" start=\"20260101000000 +0000\" stop=\"20260101010000 +0000\"><title>Show</title></programme></tv>";
            var items = CatalogImporter.ParseXmlTvAsync(new MemoryStream(Encoding.UTF8.GetBytes(xml)), [], default, stations: stations).GetAwaiter().GetResult();
            Require(items.Length == 0 && stations.Useful().Count == 2 && stations.Useful().All(x => x.Key == "a"), "guide channels without listings must be left out");
            Require(CatalogImporter.ParseM3u("#EXTINF:-1 tvg-id=\"\" tvg-chno=\"12\",Alpha\nhttps://synthetic.invalid/a.ts\n").Single().Number == "12", "channel number not read");
        });
        yield return ("guide-match-accepted-listing-is-bookable-and-survives-updates", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            const string m3u = "#EXTM3U\n#EXTINF:-1 tvg-id=\"\",TSN 1 HD\nhttps://synthetic.invalid/one.ts\n#EXTINF:-1 tvg-id=\"has.ca\",Has Guide\nhttps://synthetic.invalid/two.ts\n";
            CatalogImporter.GuideItem Show(string key) => new(key, "Hockey", at.AddHours(1), at.AddHours(2), null, "tv");
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
            Update(store, "s", m3u, [Show("has.ca")], at);
            GuideMatch.SaveStations(store.Db, "s", [new("TSN1.ca", "TSN 1"), new("has.ca", "Has Guide")], default);
            var channel = store.Db.Scalar<string>("SELECT id FROM channels WHERE name='TSN 1 HD'")!;
            string List() => JsonSerializer.Serialize(GuideMatch.Review(store));
            using (var before = JsonDocument.Parse(List()))
                Require(before.RootElement.GetProperty("items").GetArrayLength() == 1 && before.RootElement.GetProperty("sure").GetInt32() == 1
                    && before.RootElement.GetProperty("unguided").GetInt32() == 1, "review list: " + List());
            Require(GuideMatch.AcceptSureAsync(store, default).GetAwaiter().GetResult() == 1, "accept all certain matches");
            // The provider still sends no guide name; the accepted match has to supply it.
            for (var i = 0; i < 2; i++)
            {
                Update(store, "s", m3u, [Show("has.ca"), Show("TSN1.ca")], at);
                var airing = store.Db.Scalar<string>("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.guide_key='TSN1.ca' AND a.current=1")!;
                var review = new RecordingReadinessService(store, new FindService(store), new ReadOnlyStorageObservation(store))
                    .Review(new RecordingReadinessRequest(airing, channel, 0, 0, true, true, false), default);
                Require(review.Blockers.All(b => b.StartsWith("storage")), "not bookable: " + string.Join(",", review.Blockers));
            }
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM feed_presentations WHERE channel_id=?", channel) == 1, "a match must not duplicate the provider's entry");
            using (var after = JsonDocument.Parse(List()))
                Require(after.RootElement.GetProperty("items").GetArrayLength() == 0 && after.RootElement.GetProperty("accepted")[0].GetProperty("applied").GetBoolean(), "accepted list: " + List());
            Job(store, "j", channel, now + 3_600_000, now + 7_200_000);
            Require(Code(() => GuideMatch.UndoAsync(store, channel, default).GetAwaiter().GetResult()) == "channel-has-bookings", "undo must not strand a booking");
            store.Db.Execute("UPDATE jobs SET state='cancelled'");
            GuideMatch.UndoAsync(store, channel, default).GetAwaiter().GetResult();
            Require(string.IsNullOrEmpty(store.Db.Scalar<string>("SELECT guide_key FROM channels WHERE id=?", channel)), "undo should restore the provider's entry");
            GuideMatch.DismissAsync(store, channel, default).GetAwaiter().GetResult();
            Require(JsonDocument.Parse(List()).RootElement.GetProperty("items").GetArrayLength() == 0, "a dismissed channel came back");
        }));
        yield return ("guide-update-can-change-the-episode-of-a-booked-show", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            const string m3u = "#EXTM3U\n#EXTINF:-1 tvg-id=\"a.ca\",Station A\nhttps://synthetic.invalid/one.ts\n#EXTINF:-1 tvg-id=\"b.ca\",Station B\nhttps://synthetic.invalid/two.ts\n";
            CatalogImporter.GuideItem Show(string key, string? episode, int? number = null) =>
                new(key, "Mystery", at.AddHours(1), at.AddHours(2), episode, "tv") { SeasonNumber = number is null ? null : 1, EpisodeNumber = number };
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
            Update(store, "s", m3u, [Show("a.ca", "EP1", 1)], at);
            var programme = store.Db.Scalar<string>("SELECT id FROM programmes WHERE title='Mystery'")!;
            var channel = store.Db.Scalar<string>("SELECT channel_id FROM programmes WHERE id=?", programme)!;
            Job(store, "j", channel, now + 3_600_000, now + 7_200_000, programme: programme, title: "Mystery");
            store.Db.Execute("INSERT INTO series_episode_claims(rule_id,episode_key,programme_id,job_id,disposition,created_ms) VALUES('r','EP1',?,'j','scheduled',1)", programme);

            // The provider corrects the episode of the booked show; the rest of the guide must still arrive.
            Update(store, "s", m3u, [Show("a.ca", "EP2", 2), Show("b.ca", null)], at);
            string Now() => store.Db.Scalar<string>("SELECT p.episode_key||' '||p.projection_state||' '||a.current||' '||COALESCE(n.booked_number,0) FROM jobs j JOIN programmes p ON p.id=j.programme_id JOIN guide_airings a ON a.id=p.airing_id LEFT JOIN series_airing_numbers n ON n.airing_id=a.id WHERE j.id='j' AND j.state='scheduled'")!;
            Require(Now() == "EP2 current 1 1002", "booked show not moved to the corrected episode: " + Now());
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM programmes p JOIN channels c ON c.id=p.channel_id WHERE c.name='Station B'") == 1, "another station's listing was held back");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM series_episode_claims WHERE episode_key='EP1'") == 0, "the episode that isn't airing after all still counts as booked");

            // One guide holding the same show twice keeps the entry that names the episode.
            Update(store, "s", m3u, [Show("a.ca", null), Show("a.ca", "EP2", 2), Show("a.ca", null)], at);
            Require(Now() == "EP2 current 1 1002", "duplicate listing: " + Now());

            // Details withdrawn: the booking stays and still counts as that episode.
            Update(store, "s", m3u, [Show("a.ca", null)], at);
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs j JOIN programmes p ON p.id=j.programme_id JOIN guide_airings a ON a.id=p.airing_id JOIN series_airing_numbers n ON n.airing_id=a.id WHERE a.current=1 AND p.episode_key IS NULL AND n.booked_number=1002") == 1, "withdrawn details lost the booking");
        }));
        yield return ("guide-match-never-sets-another-channel-aside", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            CatalogImporter.GuideItem Show(string key) => new(key, "News", at.AddHours(1), at.AddHours(2), null, "tv");
            foreach (var (provider, listing) in new[] { ("KABC.us", "KABC.us"), ("kabc.us", "KABC.us") })
            {
                foreach (var table in new[] { "sources", "channels", "feed_identity_aliases", "guide_match_choices", "guide_stations", "source_guides" }) store.Db.Execute("DELETE FROM " + table);
                var m3u = $"#EXTM3U\n#EXTINF:-1 tvg-id=\"{provider}\",ABC 7 Los Angeles\nhttps://synthetic.invalid/one.ts\n#EXTINF:-1 tvg-id=\"\",US: KABC\nhttps://synthetic.invalid/two.ts\n";
                store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
                Update(store, "s", m3u, [Show(provider)], at);
                GuideMatch.SaveStations(store.Db, "s", [new(listing, "KABC")], default);
                Require(GuideMatch.AcceptSureAsync(store, default).GetAwaiter().GetResult() == 1, "match not offered");
                void Kept(string when) => Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_mapping_conflicts") == 0, $"{provider}: the provider's own channel was set aside {when}");
                Kept("at once");
                Update(store, "s", m3u, [Show(provider), Show(listing)], at);
                Kept("by the next update");
            }
        }));
        yield return ("guide-match-stays-quick-on-a-large-playlist", () => WithStore((store, now) =>
        {
            const int stations = 3000;
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
            var text = new StringBuilder("#EXTM3U\n");
            for (var i = 0; i < stations; i++)
                for (var copy = 0; copy < 5; copy++)
                    text.Append($"#EXTINF:-1 tvg-id=\"{(copy == 4 ? "" : $"Station{i}.us")}\",US: Station {i} Regional News\nhttps://synthetic.invalid/{i}-{copy}.ts\n");
            var m3u = text.ToString();
            Update(store, "s", m3u, Enumerable.Range(0, stations).Select(i => new CatalogImporter.GuideItem($"Station{i}.us", "Show", at.AddHours(1), at.AddHours(2), null, "tv")), at);
            GuideMatch.SaveStations(store.Db, "s", Enumerable.Range(0, stations).Select(i => new GuideMatch.Station($"Station{i}.us", $"Station {i} Regional News")).ToArray(), default);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            store.Db.Transaction(() => GuideCollisionGuard.Rebuild(store.Db, "s", store.Db.Scalar<long>("SELECT catalog_generation FROM sources"), default));
            var rebuild = clock.ElapsedMilliseconds; clock.Restart();
            GuideMatch.Review(store);
            var review = clock.ElapsedMilliseconds; clock.Restart();
            Require(rebuild < 1500 && review < 2500, $"check {rebuild} ms, page {review} ms");
            Require(GuideMatch.AcceptSureAsync(store, default).GetAwaiter().GetResult() == stations && clock.ElapsedMilliseconds < 6000, $"accept all {clock.ElapsedMilliseconds} ms");
        }));
        yield return ("guide-match-owner-choice-beats-the-name-check", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            const string m3u = "#EXTM3U\n#EXTINF:-1 tvg-id=\"CNN.us\",CNN\nhttps://synthetic.invalid/one.ts\n#EXTINF:-1 tvg-id=\"\",News Backup\nhttps://synthetic.invalid/two.ts\n";
            var show = new CatalogImporter.GuideItem("CNN.us", "News", at.AddHours(1), at.AddHours(2), null, "tv");
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Provider',1)");
            Update(store, "s", m3u, [show], at);
            GuideMatch.SaveStations(store.Db, "s", [new("CNN.us", "CNN")], default);
            var channel = store.Db.Scalar<string>("SELECT id FROM channels WHERE name='News Backup'")!;
            Require(GuideMatch.AcceptAsync(store, channel, "CNN.us", default).GetAwaiter().GetResult(), "listings already loaded should apply at once");
            Update(store, "s", m3u, [show], at);
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_eligible_channels WHERE id=? AND guide_key='CNN.us'", channel) == 1, "the accepted channel was set aside as a wrong station");
            Require(Code(() => GuideMatch.AcceptAsync(store, channel, "nope", default).GetAwaiter().GetResult()) == "guide-listing-not-found", "unknown listing accepted");
        }));
    }
}
