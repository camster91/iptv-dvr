using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class FeedQualityTests
{
    private static readonly ProcessSupervisor Supervisor = new();
    private static PlexChannels Channels(DvrStore store) => new(store, new StreamBoard(store), new ConfigurationBuilder().Build(), Supervisor);

    private static void Copies(DvrStore store) => SeedSource(store, "s", "P",
        [("sd", "tsn.ca", "CA: TSN"), ("fhd", "tsn.ca", "CA: TSN FHD"), ("uhd", "tsn.ca", "CA: TSN 4K")], [("tsn.ca", "Game", 3, 60, null)], DateTimeOffset.UtcNow);

    private static void Failed(DvrStore store, string feed, int times)
    {
        for (var i = 0; i < times; i++)
            store.Db.Execute("INSERT INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error) VALUES(?,0,?,?,0,'source-stalled')",
                feed + i, feed, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("quality-names-are-read-as-hints", () =>
        {
            foreach (var (name, hint) in new[] { ("CA: TSN 4K", 4), ("TSN ᵁᴴᴰ", 4), ("UK| BBC ONE FHD", 3), ("CBC 1080p", 3), ("CTV ᴴᴰ", 2), ("CTV HD (A)", 2), ("CTV", 1), ("4Kids", 1), ("Channel 4", 1) })
                Require(FeedQuality.Hint(name) == hint, $"{name}: {FeedQuality.Hint(name)}");
        });
        yield return ("quality-best-picture-first-unless-unreliable", () => WithStore((store, _) =>
        {
            Copies(store);
            var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings")!;
            string Order() { var first = (string)FeedCaptureHistory.Primary(store, airing)!["id"]!; return string.Join(",", FeedCaptureHistory.Candidates(store, airing, first).Select(c => c.Id).Prepend(first)); }
            Require(Order() == "uhd,fhd,sd", "by name: " + Order());
            // The one called 4K is really 720; the plain one is Full HD.
            FeedQuality.Save(store, "uhd", new(1280, 720, "h264", null, null));
            FeedQuality.Save(store, "sd", new(1920, 1080, "h264", null, null));
            Require(Order() == "sd,fhd,uhd", "measured: " + Order());
            FeedQuality.Save(store, "uhd", new(3840, 2160, "hevc", true, true), "good", "ok");
            Require(Order() == "uhd,sd,fhd", "real 4K: " + Order());
            Failed(store, "uhd", 3);
            Require(Order() == "sd,fhd,uhd", "unreliable 4K still first: " + Order());
            FeedQuality.Save(store, "sd", new(1920, 1080, "h264", true, false), "bad", "frozen");
            Require(Order().StartsWith("fhd,"), "frozen copy still first: " + Order());
            store.Db.Execute("INSERT INTO guide_feed_preferences(guide_id,channel_id,version) SELECT id,'uhd',1 FROM source_guides");
            Require(Order().StartsWith("uhd"), "main copy ignored: " + Order());
            var shown = System.Text.Json.JsonSerializer.Serialize(StationHealthService.List(store, "tsn"));
            Require(shown.Contains("\"quality\":\"4K\"") && shown.Contains("\"testProblem\":\"frozen\"") && shown.IndexOf("\"id\":\"uhd\"", StringComparison.Ordinal) < shown.IndexOf("\"id\":\"fhd\"", StringComparison.Ordinal), "page: " + shown);
        }));
        yield return ("quality-steady-copy-beats-a-sharper-one-that-keeps-dropping", () => WithStore((store, _) =>
        {
            Copies(store);
            store.Db.Execute("UPDATE channels SET enabled=1");
            var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings")!;
            store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, "uhd", airing));
            var programme = store.Db.Scalar<string>("SELECT id FROM programmes WHERE channel_id='uhd'")!;
            string Order() { var first = (string)FeedCaptureHistory.Primary(store, airing)!["id"]!; return string.Join(",", FeedCaptureHistory.Candidates(store, airing, first).Select(c => c.Id).Prepend(first)); }
            FeedQuality.Save(store, "uhd", new(3840, 2160, "hevc", true, true), "good", "ok");
            FeedQuality.Save(store, "fhd", new(1920, 1080, "h264", true, true), "good", "ok");
            // An hour each time, in pieces when it dropped.
            void Hour(string feed, string recording, int drops)
            {
                for (var i = 0; i <= drops; i++)
                    store.Db.Execute("INSERT INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error) VALUES(?,?,?,?,?,?)",
                        recording, i, feed, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 3600.0 / (drops + 1), i < drops ? "source-closed" : null);
            }
            Hour("uhd", "u1", 12);
            Require(Order().StartsWith("uhd"), "one bad evening is not enough: " + Order());
            Hour("uhd", "u2", 12);
            Require(Order() == "fhd,sd,uhd", "still first with a drop every five minutes: " + Order());
            Require(PreRollFeedCheck.BetterCopy(store, programme, "uhd") == "fhd", "the booking stays on it: " + PreRollFeedCheck.BetterCopy(store, programme, "uhd"));
            var page = System.Text.Json.JsonSerializer.Serialize(StationHealthService.List(store, "tsn"));
            Require(page.IndexOf("\"id\":\"fhd\"", StringComparison.Ordinal) < page.IndexOf("\"id\":\"uhd\"", StringComparison.Ordinal), "the page shows another order: " + page);
            // One drop an hour is ordinary television over the internet.
            for (var i = 0; i < 6; i++) Hour("uhd", "good" + i, 1);
            Require(Order().StartsWith("uhd"), "never forgiven: " + Order());
        }));
        yield return ("quality-provider-outage-is-not-held-against-a-copy", () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "P", [("a", "tsn.ca", "TSN"), ("b", "tsn.ca", "TSN HD"), ("c", "cbc.ca", "CBC"), ("d", "ctv.ca", "CTV")],
                [("tsn.ca", "Game", 0, 60, null), ("cbc.ca", "News", 0, 60, null), ("ctv.ca", "News", 0, 60, null)], DateTimeOffset.UtcNow);
            var epoch = 0;
            void Fail(string channel, string code = "source-connection-failed") => FeedCaptureHistory.Observe(store, channel, "r-" + channel, epoch++, code, null, null);
            string Marked() => string.Join(",", store.Db.Query("SELECT DISTINCT channel_id FROM feed_capture_samples WHERE source_error IS NOT NULL ORDER BY channel_id").Select(r => r["channel_id"]));
            Fail("a"); Fail("b");
            Require(Marked() == "a,b", "two copies of one station may well be that station: " + Marked());
            Fail("c");
            Require(Marked() == "", "another station fails the same way at the same time: " + Marked());
            Fail("d", "source-closed");
            Require(Marked() == "d", "a drop is still that channel's: " + Marked());
            // Something else is recording fine, so the provider is there.
            Job(store, "ok", "d", now - 1000, now + 60_000, "recording");
            store.Db.Execute("INSERT INTO recording_epochs(recording_id,epoch,directory_name,started_ms,reason,capture_channel_id) VALUES('r-ok',0,'epoch-000000',?,'producer-start','d')", now);
            store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length) VALUES('s','r-ok',0,0,'x',4,?,1)", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Fail("a"); Fail("c");
            Require(Marked() == "a,c,d", "excused although the provider was up: " + Marked());
        }));
        yield return ("quality-one-odd-label-doesnt-take-the-other-copies-away", () => WithStore((store, _) =>
        {
            SeedSource(store, "s", "P", [("main", "tsn.ca", "CA: TSN"), ("copy", "tsn.ca", "CA: TSN HD"), ("odd", "tsn.ca", "CA: Cooking Channel")], [("tsn.ca", "Game", 3, 60, null)], DateTimeOffset.UtcNow);
            store.Db.Execute("DELETE FROM guide_mapping_conflicts");
            store.Db.Execute("UPDATE channels SET enabled=1");
            var backups = FeedCaptureHistory.Candidates(store, store.Db.Scalar<string>("SELECT id FROM guide_airings")!, "main").Select(c => c.Id).ToArray();
            Require(backups.SequenceEqual(["copy"]), "backups: " + string.Join(",", backups));
        }));
        yield return ("quality-quick-look-keeps-the-last-full-test", () => WithStore((store, _) =>
        {
            FeedQuality.Save(store, "c", new(1920, 1080, "h264", true, false), "bad", "frozen", 1);
            FeedQuality.Save(store, "c", new(1280, 720, "h264", null, null));
            FeedQuality.Save(store, "c", null);
            var row = store.Db.Query("SELECT * FROM feed_quality").Single();
            Require(row["height"] is 720L && row["outcome"] is "bad" && row["moving"] is 0L, "lost the test result");
        }));
        yield return ("quality-recording-moves-to-a-better-copy", () => WithStore((store, _) =>
        {
            Copies(store);
            store.Db.Execute("UPDATE channels SET enabled=1");
            var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings")!;
            store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, "fhd", airing));
            var programme = store.Db.Scalar<string>("SELECT id FROM programmes WHERE channel_id='fhd'")!;
            string? Better() => PreRollFeedCheck.BetterCopy(store, programme, "fhd");
            FeedQuality.Save(store, "fhd", new(1920, 1080, "h264", null, null));
            Require(Better() is null, "moved because of a name");
            FeedQuality.Save(store, "uhd", new(3840, 2160, "hevc", true, true), "good", "ok");
            Require(Better() == "uhd", "4K not used: " + Better());
            FeedQuality.Save(store, "uhd", new(3840, 2160, "hevc", true, true), "bad", "buffering", 9);
            Require(Better() is null, "moved to a copy that buffers: " + Better());
            FeedQuality.Save(store, "fhd", null, "bad", "not-opening");
            Require(Better() == "sd", "stayed on a dead copy: " + Better());
            store.Db.Execute("INSERT INTO guide_feed_preferences(guide_id,channel_id,version) SELECT id,'fhd',1 FROM source_guides");
            Require(Better() is null, "moved off the owner's main copy");
        }));
        yield return ("feed-test-verdicts", () =>
        {
            var alive = new FeedProbeResult(FeedProbeOutcome.Alive, "feed-ok");
            FeedPicture Seen(bool? sound = true, bool? moving = true) => new(1920, 1080, "h264", sound, moving);
            Require(FeedTest.Judge(alive, Seen(), 1, true) == ("good", "ok"), "good");
            Require(FeedTest.Judge(alive, Seen(moving: false), 0, true).Code == "frozen", "frozen");
            Require(FeedTest.Judge(alive, Seen(sound: false), 0, true).Code == "no-sound", "silent");
            Require(FeedTest.Judge(alive, Seen(null, null), 8, true).Code == "buffering", "buffering");
            Require(FeedTest.Judge(alive, null, 0, true).Code == "no-picture" && FeedTest.Judge(alive, null, 0, false).Outcome == "good", "no picture");
            Require(FeedTest.Judge(new(FeedProbeOutcome.Dead, "source-empty"), null, 0, true) == ("bad", "not-opening"), "dead");
            Require(FeedTest.Judge(new(FeedProbeOutcome.Unknown, "source-connection-limited"), null, 0, true).Outcome == "unknown", "limit blamed on the feed");
        });
        yield return ("feed-scan-weekly-before-sunday", () => WithStore((store, _) =>
        {
            var zone = HomeTime.Zone;
            DateTimeOffset At(int day, int hour) => new(2026, 11, day, hour, 0, 0, TimeSpan.FromHours(-5)); // the 15th is a Sunday
            Require(!FeedScan.Due(store, At(11, 14), zone) && FeedScan.Due(store, At(11, 2), zone), "first scan");
            store.Db.Execute("INSERT INTO feed_scans(started_ms,finished_ms) VALUES(?,?)", At(11, 2).ToUnixTimeMilliseconds(), At(11, 5).ToUnixTimeMilliseconds());
            Require(!FeedScan.Due(store, At(12, 2), zone) && !FeedScan.Due(store, At(15, 7), zone) && FeedScan.Due(store, At(15, 2), zone), "Sunday scan");
            store.Db.Execute("INSERT INTO feed_scans(started_ms,finished_ms) VALUES(?,?)", At(15, 2).ToUnixTimeMilliseconds(), At(15, 5).ToUnixTimeMilliseconds());
            Require(!FeedScan.Due(store, At(15, 3), zone) && !FeedScan.Due(store, At(21, 2), zone) && FeedScan.Due(store, At(22, 1), zone), "next Sunday");
            Require(FeedScan.Due(store, At(25, 2), zone), "missed Sunday never made up");
        }));
        yield return ("feed-scan-report-and-note", () => WithStore((store, _) =>
        {
            SeedSource(store, "s", "P", [("a", "cbc.ca", "CA: CBC"), ("b", "cbc.ca", "CA: CBC HD"), ("c", "ctv.ca", "CA: CTV")],
                [("cbc.ca", "News", 0, 60, null), ("ctv.ca", "News", 0, 60, null)], DateTimeOffset.UtcNow);
            var list = Channels(store).List();
            Require(list.Count == 2, "list " + list.Count);
            Require(FeedScan.Note(store, list, DateTimeOffset.UtcNow) is null, "note without a scan");
            FeedScan.Start(store, true); FeedScan.Start(store, true);
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM feed_scans") == 1, "two scans at once");
            Require(FeedScan.Copies(store, list.Select(c => c.GuideId)).Length == 3, "copies");
            FeedQuality.Save(store, "a", null, "good", "ok"); FeedQuality.Save(store, "b", null, "bad", "frozen"); FeedQuality.Save(store, "c", null, "bad", "not-opening");
            var note = FeedScan.Note(store, list, DateTimeOffset.UtcNow);
            Require(note == "Channel check: 1 of 3 channel copies work well. No working copy: CTV.", "note: " + note);
            FeedScan.Finish(store, FeedScan.Current(store)!.Value.Id);
            Require(System.Text.Json.JsonSerializer.Serialize(FeedScan.Report(store, list)).Contains("\"state\":\"done\""), "report");
        }));
        yield return ("weekly-scan-uses-two-streams-at-most", () => WithStore((store, _) =>
        {
            var board = new StreamBoard(store);
            using var one = board.TryCheck(3, default, 2);
            using var two = board.TryCheck(3, default, 2);
            Require(one is not null && two is not null && board.TryCheck(3, default, 2) is null, "checks at once");
        }));
    }
}
