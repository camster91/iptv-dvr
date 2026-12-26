using System.Diagnostics;
using Dvr.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

// How long the steps of a booking take with a guide as big as a real provider's.
// --big-guide-speed <folder> [stations] [slots]: the folder is filled the first time and used again after that.
internal static class BigGuideSpeed
{
    private const int Feeds = 16_000, Rules = 18;

    internal static CatalogImporter.GuideItem[] Guide(int stations, int from, int slots, DateTimeOffset first) =>
        Enumerable.Range(0, stations).SelectMany(i => Enumerable.Range(from, slots).Select(slot =>
        {
            var start = first.AddMinutes(30 * slot);
            // Some shows run on many stations, most on one.
            var title = slot % 8 == 0 ? $"Shared show {(i + slot) % 40}" : $"Series {i}-{slot % 12}";
            return new CatalogImporter.GuideItem($"station-{i}", title, start, start.AddMinutes(30), null, "series", $"Episode {slot}", $"S01 E{slot % 90 + 1:00} " + new string('x', 180));
        })).ToArray();

    internal static CatalogImporter.M3uItem[] Playlist(int stations, int feeds) => Enumerable.Range(0, feeds).Select(i =>
    {
        var url = $"https://fixture.invalid/{i}.ts";
        return new CatalogImporter.M3uItem(FeedIdentity.ParserKey(url), $"station-{i % (stations + 400)}", $"Station {i % (stations + 400)} HD", url);
    }).ToArray();

    internal static void Publish(DvrStore store, CatalogImporter.M3uItem[] playlist, CatalogImporter.GuideItem[] guide, Action<string>? step = null)
    {
        var plan = FeedIdentity.Prepare(store, "s", playlist, default);
        var staged = GuideCatalog.Stage(guide, default); step?.Invoke("prepare (database free)");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        store.Db.Transaction(() =>
        {
            FeedIdentity.Publish(store, "s", plan, default); step?.Invoke("save channels");
            GuideCatalog.Publish(store.Db, "s", plan, staged, now, default); step?.Invoke("save shows");
            GuideCollisionGuard.Rebuild(store.Db, "s", plan.Generation, default); step?.Invoke("check stations");
            BookingMoves.Follow(store.Db, "s", now);
            new SchedulingService(store).MaterializeSourceInTransaction("s", now, default); step?.Invoke("bookings");
            store.Db.Execute("UPDATE sources SET last_import_ms=?,catalog_generation=?,version=version+1 WHERE id='s'", now, plan.Generation);
        });
        step?.Invoke("commit");
    }

    internal static void Prepare(DvrStore store, int stations, int slots)
    {
        var now = DateTimeOffset.UtcNow;
        store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','Fixture',1)");
        store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','fixture','unused',1,?)", now);
        Directory.CreateDirectory(store.MediaRoot);
        var root = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
        store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=107374182400,root_volume=?,root_file_id=? WHERE id=1", root.Volume, root.FileId);
        var first = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        Publish(store, Playlist(stations, Feeds), Guide(stations, -48, slots, first)); // last night's guide, now partly over
        Publish(store, Playlist(stations, Feeds), Guide(stations, 0, slots, first));
        for (var i = 0; i < Rules; i++)
        {
            // A third of the shows are nowhere to be found, which means looking everywhere.
            var station = i * 7; var title = i % 3 == 0 ? $"Gone {i}" : $"Series {station}-{i % 12}";
            store.Db.Execute("""
                INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version)
                SELECT ?,'u',1,g.id,g.anchor_channel_id,?,?,'auto',1 FROM source_guides g WHERE g.guide_key=?
                """, $"rule{i:00}", title, FindFold.Normalize(title), $"station-{station}");
        }
    }

    internal static IQueryCollection Query(params (string Key, string Value)[] values) => new QueryCollection(values.ToDictionary(x => x.Key, x => new StringValues(x.Value)));

    internal static void Run(string folder, int stations = 2_400, int slots = 104)
    {
        var state = Path.Combine(folder, "state"); var clock = Stopwatch.StartNew();
        void Step(string name) { Console.WriteLine($"{clock.ElapsedMilliseconds,7} ms  {name}"); clock.Restart(); }
        T Timed<T>(string name, Func<T> work) { clock.Restart(); var result = work(); Step(name); return result; }
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:StateRoot"] = state, ["Dvr:MediaRoot"] = Path.Combine(folder, "media") }).Build();
        var filled = File.Exists(Path.Combine(folder, "filled"));
        using var store = Timed("open", () => new DvrStore(config));
        if (!filled) { Prepare(store, stations, slots); File.WriteAllText(Path.Combine(folder, "filled"), ""); Step("fill"); }
        Console.WriteLine($"{store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings WHERE current=1")} shows, {store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings")} with old ones");
        var find = new FindService(store); var storage = new ReadOnlyStorageObservation(store);
        var readiness = new RecordingReadinessService(store, find, storage);
        var intents = new RecordingIntentService(store, readiness, storage, new SchedulingService(store));
        for (var round = 0; round < 2; round++)
        {
            var number = 100 + Random.Shared.Next(1000);
            var group = Timed("search", () => find.Groups(Query(("search", $"series {number}-"))).Items[0]);
            Timed("search a station", () => find.Groups(Query(("search", $"station {number}"))).Items.Count);
            var airing = Timed("showings", () => find.Airings(group.Id, Query()).Items[^1]);
            var feed = Timed("channels of a showing", () => find.Feeds(airing.Id, Query()).Items[0]);
            var review = Timed("review", () => readiness.Review(new RecordingReadinessRequest(airing.Id, feed.Id, 60, 120, true, true, true), default));
            var reply = Timed("book", () => intents.CommitAsync("u", new RecordingIntentRequest(Guid.NewGuid().ToString("D"), airing.Id, feed.Id, review.CatalogueVersion, review.SettingsVersion, true, true, true, 60, 120), default).GetAwaiter().GetResult());
            Console.WriteLine($"            {reply.Status} {(reply.Status == 201 ? "" : reply.Payload)}");
            Timed("guide page", () => find.Guide(Query(), "u").Items.Count);
        }
        var watch = new SeriesWatch(store, readiness, intents);
        foreach (var round in new[] { "first", "second" })
            Timed($"series check, {round} time", () => { foreach (var rule in watch.Active()) watch.CheckAsync("u", (string)rule["id"]!, default).GetAwaiter().GetResult(); return 0; });
        store.Db.Execute("UPDATE jobs SET state='cancelled'"); store.Db.Execute("DELETE FROM recording_intents");
        using var saved = new CancellationTokenSource(); long slowest = 0, asked = 0;
        var other = Task.Run(() =>
        {
            while (!saved.IsCancellationRequested)
            {
                var wait = Stopwatch.StartNew();
                store.Db.Query("SELECT id FROM sessions WHERE token_hash=?", "none"); ControlReadModels.Activity(store); find.Guide(Query(), "u");
                slowest = Math.Max(slowest, wait.ElapsedMilliseconds); asked++;
            }
        });
        clock.Restart();
        var hour = DateTimeOffset.UtcNow; hour = new DateTimeOffset(hour.Year, hour.Month, hour.Day, hour.Hour, 0, 0, TimeSpan.Zero);
        Publish(store, Playlist(stations, Feeds), Guide(stations, 12, slots, hour), name => Step("guide update: " + name));
        saved.Cancel(); other.Wait();
        Console.WriteLine($"{slowest,7} ms  the slowest of {asked} times someone opened the guide during that update");
    }
}
