using System.Net;
using System.Text;
using System.Text.Json;
using Dvr.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static R43Fixture;

internal static class SelfRepairTests
{
    internal static IEnumerable<(string, Action)> Cases() =>
    [
        ("frozen-is-told-from-busy", Frozen),
        ("a-crash-is-told-from-being-stopped", Crashes),
        ("a-broken-worker-counts-as-a-crash", BrokenWorker),
        ("database-keeps-a-large-guide-at-hand", () => WithStore((store, _) => Require(store.Db.Scalar<long>("PRAGMA cache_size") == -262144, "a big guide update would hold the database for minutes"))),
        ("nightly-copy-is-good-and-never-replaced-by-a-bad-one", Nightly),
        ("a-broken-off-guide-update-is-not-the-last-one", BrokenUpdate),
        ("sonarr-stops-looking-for-a-recorded-episode", Sonarr),
    ];

    private static void Crashes()
    {
        foreach (var crash in new uint[] { 0xE0434352, 0x80131623, 0xC0000005, 0xC00000FD, 0xC0000409 }) Require(SelfRepair.Crashed(unchecked((int)crash)), $"{crash:X} is a crash");
        // Ended normally, by Task Manager, by Stop-Process, by Ctrl+C or a closed window, or because Windows shuts down.
        foreach (var stop in new uint[] { 0, 1, 0xFFFFFFFF, 0xC000013A, 0x40010004, 0xC0000142 }) Require(!SelfRepair.Crashed(unchecked((int)stop)), $"{stop:X} is somebody stopping the DVR");
        WithStore((store, now) =>
        {
            Require(SelfRepair.Allowed(store.StateRoot, now) && SelfRepair.Allowed(store.StateRoot, now) && SelfRepair.Allowed(store.StateRoot, now), "gave up too early");
            Require(!SelfRepair.Allowed(store.StateRoot, now) && SelfRepair.Restarts(store.StateRoot).Count == 3, "restarts for ever");
            Require(SelfRepair.Allowed(store.StateRoot, now + 90_000_000), "never again after a bad day");
        });
    }

    private sealed class Breaks : Microsoft.Extensions.Hosting.BackgroundService
    { protected override async Task ExecuteAsync(CancellationToken ct) { await Task.Yield(); throw new InvalidOperationException("synthetic"); } }

    // The host then stops as if somebody had asked for it, and would stay off.
    private static void BrokenWorker()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(); builder.Logging.ClearProviders();
        using (var fine = builder.Build()) { fine.Start(); Require(!SelfRepair.Broke(fine.Services.GetServices<IHostedService>()), "nothing was wrong"); fine.StopAsync().Wait(); }
        builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(); builder.Logging.ClearProviders(); builder.Services.AddHostedService<Breaks>();
        using var host = builder.Build(); host.Start(); host.WaitForShutdownAsync().Wait(20_000);
        Require(SelfRepair.Broke(host.Services.GetServices<IHostedService>()), "a broken worker was taken for a normal stop");
    }

    private static void Frozen()
    {
        string? Last(Func<int, (bool, long, bool)> at, int checks, bool working = false) { var pulse = new SelfRepair.Pulse(); string? said = null; for (var i = 0; i < checks && said is null; i++) { var (a, b, c) = at(i); said = pulse.Observe(a, b, c, working ? i : 0); } return said; }
        Require(Last(i => (true, i + 1, false), 100) is null, "a healthy DVR was restarted");
        Require(Last(i => (i % 9 != 0, i + 1, false), 100) is null, "slow answers were taken for a freeze");
        Require(Last(i => (false, 5, false), 11) == "database" && Last(i => (false, 5, false), 9) is null, "stuck database");
        Require(Last(i => (true, 5, false), 22) == "recorder", "stuck recorder");
        Require(Last(i => (true, 5, true), 100) is null && Last(i => (true, 0, false), 100) is null, "long work or start-up was taken for a freeze");
        Require(Last(i => (false, 5, false), 200, working: true) is null, "a long guide update was taken for a freeze");
        WithStore((store, _) =>
        {
            using var stop = new ManualResetEventSlim(); using var inside = new ManualResetEventSlim();
            var update = Task.Run(() => store.Db.Transaction(() => { inside.Set(); while (!stop.IsSet) store.Db.Scalar<long>("SELECT 1"); }));
            inside.Wait();
            var before = store.Db.Steps;
            Thread.Sleep(50);
            var after = store.Db.Steps; // read while the update still holds the database
            stop.Set(); update.Wait();
            Require(after > before, "work inside an update can't be seen");
        });
    }

    private static void Nightly() => WithStore((store, now) =>
    {
        var night = new DateTimeOffset(2026, 3, 4, 4, 0, 0, TimeSpan.FromHours(-5));
        Require(NightlyCare.Due(store, night) && NightlyCare.Run(store, night), "no copy made");
        Require(!NightlyCare.Due(store, night.AddHours(1)) && !NightlyCare.Due(store, night.AddHours(10)) && NightlyCare.Due(store, night.AddDays(1)) && NightlyCare.Due(store, night.AddHours(40)), "wrong nights");
        var copy = Path.Combine(NightlyCare.Folder(store), "dvr-Wednesday.sqlite3");
        store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('later','Later',1)");
        using (var back = new NativeSqlite(copy)) Require(back.Scalar<long>("SELECT COUNT(*) FROM sources") == 0 && back.Scalar<long>("SELECT COUNT(*) FROM settings") == 1, "the copy is not the database of that night");
        Require(Directory.GetFiles(NightlyCare.Folder(store)).Length == 1, "leftovers");
        Require(!NightlyCare.Warnings(store, night).Any(), "warned for nothing");
        // Something in the way of the copy: the earlier one stays and the owner hears about it when it lasts.
        Directory.CreateDirectory(Path.Combine(NightlyCare.Folder(store), "making.sqlite3"));
        var before = File.ReadAllBytes(copy);
        Require(!NightlyCare.Run(store, night.AddDays(7)) && File.ReadAllBytes(copy).SequenceEqual(before), "a failed night touched the good copy");
        Require(NightlyCare.Warnings(store, night.AddDays(7)).Single().Text.Contains("March 4"), "no warning");
        File.WriteAllText(Path.Combine(store.StateRoot, "self-restarts.json"), $"[{night.ToUnixTimeMilliseconds()}]");
        Require(NightlyCare.Warnings(store, night.AddHours(1)).Any(w => w.Text.Contains("restarted itself")), "the restart was kept quiet");
    });

    private static void BrokenUpdate() => WithStore((store, now) =>
    {
        void Mark() => store.Db.Execute("UPDATE automatic_guide_refresh_run SET source_id='s',source_version=1,actor_user_id='u',actor_auth_version=1,started_ms=?,last_code='machine-command-outcome-unknown' WHERE id=1", now);
        IReadOnlyDictionary<string, object?> Status() => store.Db.Query("SELECT * FROM automatic_guide_refresh_status WHERE source_id='s'").Single();
        store.Db.Execute("INSERT INTO sources(id,name,enabled,version,playlist_ref,epg_ref,last_import_ms) VALUES('s','S',1,1,'p','e',?)", now - 90_000_000);
        store.Db.Execute("INSERT INTO automatic_guide_refresh_status(source_id,last_attempt_ms,last_code,quarantined) VALUES('s',?,'machine-command-outcome-unknown',1)", now);
        using var metadata = new LocalMcpMetadataService(new CatalogImporter(store, new SchedulingService(store), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()));
        var worker = new AutomaticGuideRefreshWorker(store, metadata, null!, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Mark();
        Require(!worker.SelectDue(now, now + 60_000_000, out _), "an update was started over a marked one");
        Require(AutomaticGuideRefreshWorker.Settle(store, now), "not settled");
        Require(Status()["last_code"] is "metadata-refresh-cancelled" && Status()["quarantined"] is 0L && !worker.SelectDue(now, now, out _), "no pause before the next try");
        Require(worker.SelectDue(now, now + 16 * 60_000, out _), "guide updates never start again after a restart halfway");
        // The DVR stopped just after the new guide was saved: that one counts.
        Mark();
        store.Db.Execute("UPDATE sources SET version=2,last_import_ms=? WHERE id='s'", now + 5);
        AutomaticGuideRefreshWorker.Settle(store, now + 10);
        Require(Status()["last_code"] is "ok" && Status()["last_success_ms"] is long at && at == now + 5 && Status()["next_retry_ms"] is null, "a saved guide was counted as failed");
    });

    private static void Sonarr() => WithStore((store, now) =>
    {
        store.Db.Execute("CREATE TABLE plex_exports(recording_id TEXT PRIMARY KEY,state TEXT)");
        void Recorded(string id, string show, int number, string? subtitle, string status = "complete", string? flag = null)
        {
            Job(store, id, "c", now - 5000, now - 1000, status, "p" + id, show);
            store.Db.Execute("UPDATE recordings SET finished_ms=? WHERE job_id=?", now, id);
            store.Db.Execute("INSERT INTO guide_airings(id,guide_id,title,start_ms,end_ms,identity,category,metadata_fingerprint,generation,current,subtitle) VALUES(?,'g',?,?,?,'titleOnly','tv',?,1,1,?)", "a" + id, show, now + number, now + 9000, id, subtitle);
            store.Db.Execute("INSERT INTO programmes(id,airing_id,channel_id,title,start_ms,end_ms,identity,category) VALUES(?,?,'c',?,?,?,'titleOnly','tv')", "p" + id, "a" + id, show, now + number, now + 9000);
            store.Db.Execute("INSERT INTO series_airing_numbers(airing_id,number) VALUES(?,?)", "a" + id, number);
            store.Db.Execute("INSERT INTO recording_checks(recording_id,code,checked_ms) VALUES(?,?,0)", "r-" + id, flag);
            store.Db.Execute("INSERT INTO plex_exports VALUES(?,'delivered')", "r-" + id);
        }
        Recorded("good", "Drama", 1002, "The Storm"); Recorded("have", "Drama", 1003, null); Recorded("named", "Drama", 1004, "Quite Another"); Recorded("half", "Drama", 1005, null, "partial");
        Recorded("odd", "Drama", 1006, null, flag: ShowCheck.OtherShow); Recorded("unknown", "Elsewhere", 1001, null);
        var fake = new Fake();
        using var client = new HttpClient(fake);
        void Run() => SonarrLink.RunAsync(store, client, new Uri("http://127.0.0.1:1/api/v3/"), "key", now, default).GetAwaiter().GetResult();
        Run(); Run();
        Require(string.Join("|", fake.Changes) == "{\"episodeIds\":[2],\"monitored\":false}", string.Join("|", fake.Changes));
        store.Db.Execute("INSERT INTO recording_content_reviews(recording_id,reason) VALUES('r-good','wrong-programme')");
        Run(); Run();
        Require(fake.Changes.Count == 2 && fake.Changes[1] == "{\"episodeIds\":[2],\"monitored\":true}", "not put back exactly once");
    });

    private sealed class Fake : HttpMessageHandler
    {
        internal List<string> Changes { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.Headers.GetValues("X-Api-Key").Single() == "key", "no key");
            if (request.Method == HttpMethod.Put) { Changes.Add(await request.Content!.ReadAsStringAsync(ct)); return new(HttpStatusCode.Accepted) { Content = new StringContent("[]") }; }
            var body = request.RequestUri!.AbsolutePath.EndsWith("/series", StringComparison.Ordinal) ? "[{\"id\":7,\"title\":\"Drama (2024)\"}]"
                : JsonSerializer.Serialize(new[] { (2, "The Storm", false), (3, "Calm", true), (4, "Sunrise", false), (5, "E", false), (6, "F", false) }
                    .Select(e => new { id = e.Item1, seasonNumber = 1, episodeNumber = e.Item1, title = e.Item2, monitored = true, hasFile = e.Item3 }));
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
