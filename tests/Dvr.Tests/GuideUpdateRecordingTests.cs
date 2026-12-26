using System.Net;
using System.Text;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

// What a guide update may do to a recording that is about to start.
internal static class GuideUpdateRecordingTests
{
    private const string List = "https://synthetic.invalid/list", Epg = "https://synthetic.invalid/guide";

    // Answers the playlist at once and holds the guide back until told.
    private sealed class SlowGuide(string playlist, string guide, TaskCompletionSource asked, Task release) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var slow = request.RequestUri!.ToString() == Epg;
            if (slow) { asked.TrySetResult(); await release.WaitAsync(ct); }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(slow ? guide : playlist)) };
        }
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("guide-update-under-way-never-holds-up-a-stream", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            var playlist = Playlist(("tsn.ca", "TSN", "https://synthetic.invalid/one.ts"), ("tsn.ca", "TSN HD", "https://synthetic.invalid/two.ts"));
            var guide = Guide([("tsn.ca", "TSN")], ("tsn.ca", "Game", at.AddMinutes(-1), 60));
            Provider(store, "s", "P", List, Epg);
            Update(store, "s", new() { [List] = playlist, [Epg] = guide });
            var main = store.Db.Scalar<string>("SELECT id FROM channels WHERE name='TSN'")!;
            var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE current=1")!;
            var programme = store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, main, airing));
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var importer = new CatalogImporter(store, new SchedulingService(store), new ConfigurationBuilder().Build(),
                (_, _, _, _) => Task.FromResult(new HttpClient(new SlowGuide(playlist, guide, asked, release.Task))));
            var import = Task.Run(() => importer.ImportAsync("s", default));
            try
            {
                Require(asked.Task.Wait(10_000), "the guide was never asked for");
                using var limit = new CancellationTokenSource(3000);
                Require(store.SnapshotChannelStreamAsync(main, limit.Token, programme).GetAwaiter().GetResult().EndsWith("one.ts"), "wrong stream");
                var plan = FeedCaptureHistory.Candidates(store, airing, main);
                Require(store.SnapshotAlternateStreamAsync(programme, main, plan, new HashSet<string> { main }, new HashSet<Uri>(), limit.Token).GetAwaiter().GetResult() is not null, "no backup copy");
                // Changes to the channels still wait their turn.
                var change = store.LockSourceAsync("s", default);
                Require(!change.Wait(200), "a change got in during the update");
                release.SetResult();
                import.GetAwaiter().GetResult();
                change.GetAwaiter().GetResult().Dispose();
            }
            finally { release.TrySetResult(); try { import.Wait(10_000); } catch (AggregateException) { } }
        }));
        yield return ("guide-update-under-way-still-lets-a-show-be-booked", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            var playlist = Playlist(("tsn.ca", "TSN", "https://synthetic.invalid/one.ts"));
            string Shows(int minutes) => Guide([("tsn.ca", "TSN")], ("tsn.ca", "Game", at.AddMinutes(minutes), 60));
            Provider(store, "s", "P", List, Epg);
            Update(store, "s", new() { [List] = playlist, [Epg] = Shows(30) });
            var root = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=107374182400,root_volume=?,root_file_id=? WHERE id=1", root.Volume, root.FileId);
            store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','fixture','unused',1,?)", now);
            var feed = store.Db.Scalar<string>("SELECT id FROM channels")!;
            var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE current=1")!;
            var storage = new ReadOnlyStorageObservation(store);
            var readiness = new RecordingReadinessService(store, new FindService(store), storage);
            var review = readiness.Review(new RecordingReadinessRequest(airing, feed, 0, 0, true, true, false), default);
            Require(review.Blockers.Count == 0, "not bookable: " + string.Join(",", review.Blockers));
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The guide that is coming in has the show ten minutes later.
            var importer = new CatalogImporter(store, new SchedulingService(store), new ConfigurationBuilder().Build(),
                (_, _, _, _) => Task.FromResult(new HttpClient(new SlowGuide(playlist, Shows(40), asked, release.Task))));
            var import = Task.Run(() => importer.ImportAsync("s", default));
            try
            {
                Require(asked.Task.Wait(10_000), "the guide was never asked for");
                using var limit = new CancellationTokenSource(3000);
                var reply = new RecordingIntentService(store, readiness, storage, new SchedulingService(store)).CommitAsync("u",
                    new RecordingIntentRequest(Guid.NewGuid().ToString("D"), airing, feed, review.CatalogueVersion, review.SettingsVersion, true, true, false, 0, 0), limit.Token).GetAwaiter().GetResult();
                Require(reply.Status == 201, "booking refused: " + reply.Payload);
                release.SetResult();
                import.GetAwaiter().GetResult();
                Require(store.Db.Scalar<long>("SELECT start_ms FROM jobs WHERE state='scheduled'") == at.AddMinutes(40).ToUnixTimeSeconds() * 1000, "the booking didn't follow the new guide");
            }
            finally { release.TrySetResult(); try { import.Wait(10_000); } catch (AggregateException) { } }
        }));
        foreach (var named in new[] { false, true })
        yield return ("guide-update-under-way-still-lets-a-time-block-be-booked" + (named ? "-when-it-brings-listings" : ""), () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            string Channels(string sports) => Playlist(("tsn.ca", "TSN", "https://synthetic.invalid/one.ts"), (sports, "Local Sports", "https://synthetic.invalid/two.ts"), ("", "Local News", "https://synthetic.invalid/three.ts"));
            string Shows(params (string, string, DateTimeOffset, int)[] more) => Guide([("tsn.ca", "TSN"), ("local.us", "Local Sports")], [("tsn.ca", "Game", at.AddMinutes(30), 60), .. more]);
            Provider(store, "s", "P", List, Epg);
            Update(store, "s", new() { [List] = Channels(""), [Epg] = Shows() });
            var root = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=107374182400,root_volume=?,root_file_id=? WHERE id=1", root.Volume, root.FileId);
            store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','fixture','unused',1,?)", now);
            string Id(string name) => store.Db.Scalar<string>("SELECT id FROM channels WHERE name=?", name)!;
            var (sports, news) = (Id("Local Sports"), Id("Local News"));
            var storage = new ReadOnlyStorageObservation(store);
            var readiness = new RecordingReadinessService(store, new FindService(store), storage);
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The guide that is coming in may name the channel for the first time.
            var importer = new CatalogImporter(store, new SchedulingService(store), new ConfigurationBuilder().Build(),
                (_, _, _, _) => Task.FromResult(new HttpClient(new SlowGuide(Channels(named ? "local.us" : ""),
                    named ? Shows(("local.us", "Real show", at.AddHours(1), 60)) : Shows(), asked, release.Task))));
            var import = Task.Run(() => importer.ImportAsync("s", default));
            try
            {
                Require(asked.Task.Wait(10_000), "the guide was never asked for");
                using var limit = new CancellationTokenSource(3000);
                var block = TimeBlocks.Between(now, now + 86_400_000)[2];
                var airing = TimeBlocks.OpenAsync(store, sports, block.StartMs, limit.Token).GetAwaiter().GetResult();
                TimeBlocks.OpenAsync(store, news, block.StartMs, limit.Token).GetAwaiter().GetResult(); // Opened, never booked.
                var review = readiness.Review(new RecordingReadinessRequest(airing, sports, 0, 0, true, true, false), default);
                var reply = new RecordingIntentService(store, readiness, storage, new SchedulingService(store)).CommitAsync("u",
                    new RecordingIntentRequest(Guid.NewGuid().ToString("D"), airing, sports, review.CatalogueVersion, review.SettingsVersion, true, true, false, 0, 0), limit.Token).GetAwaiter().GetResult();
                Require(reply.Status == 201, "booking refused: " + reply.Payload);
                release.SetResult();
                import.GetAwaiter().GetResult();
                var job = store.Db.Query("SELECT state,start_ms,programme_id FROM jobs").Single();
                Require((string)job["state"]! == "scheduled" && (long)job["start_ms"]! == block.StartMs, "the booking changed");
                Require(store.SnapshotChannelStreamAsync(sports, default, (string)job["programme_id"]!).GetAwaiter().GetResult().EndsWith("two.ts"), "it can no longer be recorded");
                Require(store.Db.Scalar<long>("SELECT current FROM guide_airings WHERE id=?", airing) == 1, "the block is gone from the guide");
                Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN channels c ON c.guide_key=g.guide_key WHERE c.id=? AND a.current=1", news) > 10, "the opened blocks are gone");
                // And the next update leaves it alone too.
                Update(store, "s", new() { [List] = Channels(named ? "local.us" : ""), [Epg] = named ? Shows(("local.us", "Real show", at.AddHours(1), 60)) : Shows() });
                Require(store.SnapshotChannelStreamAsync(sports, default, (string)job["programme_id"]!).GetAwaiter().GetResult().EndsWith("two.ts"), "the next update lost it");
            }
            finally { release.TrySetResult(); try { import.Wait(10_000); } catch (AggregateException) { } }
        }));
        yield return ("guide-gap-still-records-the-booked-show", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            var playlist = Playlist(("tsn.ca", "TSN", "https://synthetic.invalid/one.ts"), ("tsn.ca", "TSN HD", "https://synthetic.invalid/two.ts"), ("cbc.ca", "CBC", "https://synthetic.invalid/cbc.ts"));
            (string, string)[] stations = [("tsn.ca", "TSN"), ("cbc.ca", "CBC")];
            void Listed(params (string, string, DateTimeOffset, int)[] shows) =>
                Update(store, "s", new() { [List] = playlist, [Epg] = Guide(stations, [("cbc.ca", "News", at, 600), .. shows]) });
            Provider(store, "s", "P", List, Epg);
            Listed(("tsn.ca", "Blue Jays at Yankees", at.AddMinutes(5), 60));
            var main = store.Db.Scalar<string>("SELECT id FROM channels WHERE name='TSN'")!;
            var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE title LIKE 'Blue%'")!;
            var programme = store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, main, airing));
            Job(store, "j", main, now + 300_000, now + 3_900_000, programme: programme, title: "Blue Jays at Yankees");
            string Stream()
            {
                try { return store.SnapshotChannelStreamAsync(main, default, programme).GetAwaiter().GetResult(); }
                catch (InvalidOperationException ex) { return ex.Message; }
            }
            bool Backup()
            {
                if (store.CurrentAiring(programme, main) is not { } listed) return false;
                return store.SnapshotAlternateStreamAsync(programme, main, FeedCaptureHistory.Candidates(store, listed, main, booked: true), new HashSet<string> { main }, new HashSet<Uri>(), default).GetAwaiter().GetResult() is not null;
            }
            Listed();
            Require(Stream().EndsWith("one.ts"), "nothing listed any more: " + Stream());
            Require(Backup(), "no backup copy once the listing is gone");
            Listed(("tsn.ca", "MLB: Blue Jays at Yankees", at.AddMinutes(5), 60));
            Require(Stream().EndsWith("one.ts"), "the same show under a longer name: " + Stream());
            Listed(("tsn.ca", "Before", at.AddMinutes(-60), 65), ("tsn.ca", "After", at.AddMinutes(65), 60));
            Require(Stream().EndsWith("one.ts"), "shows on either side: " + Stream());
            Listed(("tsn.ca", "Before", at.AddMinutes(-60), 75), ("tsn.ca", "After", at.AddMinutes(55), 60));
            Require(Stream().EndsWith("one.ts") && Backup(), "neighbours that run ten minutes into it: " + Stream());
            Listed(("tsn.ca", "Yankees vs. Blue Jays (Game 2)", at.AddMinutes(5), 60));
            Require(Stream().EndsWith("one.ts") && Backup(), "the same game in other words: " + Stream());
            Listed(("tsn.ca", "Curling", at.AddMinutes(5), 30), ("tsn.ca", "Darts", at.AddMinutes(35), 30));
            Require(Stream() == "programme-channel-unavailable", "two other shows are on instead: " + Stream());
            Listed(("tsn.ca", "Curling", at.AddMinutes(5), 60));
            Require(Stream() == "programme-channel-unavailable" && !Backup(), "another show is on now: " + Stream());
            Listed();
            store.Db.Execute("UPDATE channels SET guide_override_state='cleared',guide_key=NULL WHERE id=?", main);
            Require(!Stream().EndsWith("one.ts"), "the owner said this isn't that station");
        }));
        yield return ("guide-update-that-drops-the-booked-copy-still-records", () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            (string, string, string) one = ("tsn.ca", "TSN", "https://synthetic.invalid/one.ts"), two = ("tsn.ca", "TSN HD", "https://synthetic.invalid/two.ts"), other = ("cbc.ca", "CBC", "https://synthetic.invalid/cbc.ts");
            var guide = Guide([("tsn.ca", "TSN"), ("cbc.ca", "CBC")], ("tsn.ca", "Game", at.AddMinutes(5), 60), ("cbc.ca", "News", at, 600));
            void Listed(params (string?, string, string)[] channels) => Update(store, "s", new() { [List] = Playlist(channels), [Epg] = guide });
            Provider(store, "s", "P", List, Epg);
            Listed(one, two, other);
            string Id(string name) => store.Db.Scalar<string>("SELECT id FROM channels WHERE name=?", name)!;
            var main = Id("TSN");
            var programme = store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, main, store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE title='Game'")!));
            Job(store, "j", main, now + 300_000, now + 3_900_000, programme: programme, title: "Game");
            (string Channel, string Programme) Booked() => store.Db.Query("SELECT channel_id,programme_id FROM jobs WHERE id='j'").Select(r => ((string)r["channel_id"]!, (string)r["programme_id"]!)).Single();
            string Stream(bool lastKnown = false)
            {
                try { return store.SnapshotChannelStreamAsync(Booked().Channel, default, Booked().Programme, lastKnown).GetAwaiter().GetResult(); }
                catch (InvalidOperationException ex) { return ex.Message; }
            }
            Listed(two, other);
            Require(Stream() == "programme-channel-unavailable" && BookedChannel.Move(store, "j"), "the other copy wasn't taken: " + Stream());
            Require(Booked().Channel == Id("TSN HD") && Stream().EndsWith("two.ts"), "moved to the wrong one: " + Stream());
            // Now the station is gone from the list altogether. Its last link often still works.
            Listed(other);
            Require(!BookedChannel.Move(store, "j") && !Stream().EndsWith("two.ts") && Stream(lastKnown: true).EndsWith("two.ts"), "gave up: " + Stream(lastKnown: true));
            store.Db.Execute("UPDATE channels SET enabled=0 WHERE name='TSN HD'");
            Require(!Stream(lastKnown: true).EndsWith("two.ts"), "the owner switched it off");
        }));
        yield return ("guide-titles-that-mean-the-same-show", () =>
        {
            foreach (var (one, other, same) in new[]
            {
                ("Hockey", "Hockey: Leafs at Habs", true), ("Blue Jays at Yankees", "Yankees vs. Blue Jays", true), ("MLB Baseball: Toronto Blue Jays at New York Yankees", "Blue Jays @ Yankees", true),
                ("The Price Is Right", "Price is Right, The", true), ("CTV News", "News at Six", false), ("Curling", "Blue Jays at Yankees", false), ("NHL Tonight", "NHL Hockey", false), ("The Voice", "The View", false), ("", "Curling", false),
            })
                Require(FindFold.SameShow(one, other) == same && FindFold.SameShow(other, one) == same, $"{one} / {other}");
        });
    }
}
