using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class AppUpdateTests
{
    private static string Refused(Action action) { try { action(); return ""; } catch (FindException ex) { return ex.Code; } }

    // An app folder the way packaging/build.sh makes it.
    private static string App(string folder, string version, params string[] more)
    {
        var files = new[] { "Dvr.Host.exe", "Dvr.Host.dll", "wwwroot/index.html", "tools/ffmpeg/ffmpeg.exe", AppUpdate.Marker, AppUpdate.Contents }.Concat(more).ToArray();
        foreach (var file in files) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!); File.WriteAllText(Path.Combine(folder, file), version); }
        File.WriteAllText(Path.Combine(folder, AppUpdate.Marker), """{"system":"win-x64","repository":"someone/iptv-dvr"}""");
        File.WriteAllLines(Path.Combine(folder, AppUpdate.Contents), files);
        return folder;
    }

    private static void InFolder(Action<string> check)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "iptv-dvr-update-" + Guid.NewGuid().ToString("N"))).FullName;
        try { check(root); } finally { Directory.Delete(root, true); }
    }

    private static UpdatePlan Ready(string root)
    {
        var state = Directory.CreateDirectory(Path.Combine(root, "state")).FullName;
        File.WriteAllText(Path.Combine(state, "dvr.sqlite3"), "old database"); File.WriteAllText(Path.Combine(state, "dvr.sqlite3-wal"), "old wal"); File.WriteAllText(Path.Combine(state, "config.json"), "old settings");
        var app = App(Path.Combine(root, "app"), "1.0.0"); File.WriteAllText(Path.Combine(app, "unins000.exe"), "uninstaller"); File.WriteAllText(Path.Combine(app, "wwwroot", "mine.txt"), "mine");
        var fresh = App(app + AppUpdate.NewEnding, "1.1.0", "added.dll");
        AppUpdate.CarryOver(app, fresh);
        return new(app, fresh, state, 0, ["--one"], "http://127.0.0.1:1", "1.0.0", "1.1.0");
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("update-knows-a-newer-version", () =>
        {
            foreach (var (candidate, current, newer) in new[] { ("1.0.1", "1.0.0", true), ("1.10.0", "1.9.9", true), ("2.0.0", "2.0.0-beta", true), ("1.0.0", "1.0.0", false), ("1.0.0", "1.0.1", false),
                ("1.1.0-beta", "1.0.0", false), ("latest", "1.0.0", false), ("1.1.0", "", false), ("1.1.0", "0.0.0-dev", true) })
                Require(AppUpdate.Newer(candidate, current) == newer, $"{candidate} over {current}");
        });
        yield return ("update-is-only-for-packaged-downloads", () => InFolder(root =>
        {
            Require(AppUpdate.Package(root) is null, "a DVR built by hand would look for updates");
            Require(AppUpdate.Package(App(Path.Combine(root, "app"), "1")) is { System: "win-x64", Repository: "someone/iptv-dvr" }, "the marker isn't read");
            File.WriteAllText(Path.Combine(root, AppUpdate.Marker), """{"system":"win-x64","repository":"../../evil"}""");
            Require(AppUpdate.Package(root) is null, "a strange address was accepted");
        }));
        yield return ("update-takes-only-the-real-file", () => InFolder(root =>
        {
            const string answer = """{"tag_name":"v1.1.0","html_url":"https://github.com/someone/iptv-dvr/releases/tag/v1.1.0","assets":[{"name":"iptv-dvr-1.1.0-win-x64.zip","size":5,"browser_download_url":"https://github.com/someone/iptv-dvr/releases/download/v1.1.0/iptv-dvr-1.1.0-win-x64.zip"},{"name":"SHA256SUMS","size":5,"browser_download_url":"https://github.com/someone/iptv-dvr/releases/download/v1.1.0/SHA256SUMS"}]}""";
            var release = AppUpdate.Read(answer, "win-x64", "https://github.com/someone/iptv-dvr/")!;
            Require(release is { Version: "1.1.0", Bytes: 5 } && release.Zip!.EndsWith("win-x64.zip") && release.Sums is not null, "read as " + release);
            Require(AppUpdate.Read(answer.Replace("https://github.com/someone/iptv-dvr/releases/download/v1.1.0/iptv", "https://elsewhere.example.test/iptv"), "win-x64", "https://github.com/someone/iptv-dvr/")!.Zip is null, "would download from anywhere");
            var zip = Path.Combine(root, "a.zip"); File.WriteAllText(zip, "hello"); var sum = Convert.ToHexString(SHA256.HashData("hello"u8)).ToLowerInvariant();
            AppUpdate.Verify(zip, "a.zip", $"{new string('0', 64)}  b.zip\n{sum}  a.zip\n");
            foreach (var sums in new[] { $"{new string('0', 64)}  a.zip\n", $"{sum}  b.zip\n", "" }) Require(Refused(() => AppUpdate.Verify(zip, "a.zip", sums)) == "update-damaged", "accepted a file that isn't the published one");
        }));
        yield return ("update-is-looked-through-before-anything-changes", () => InFolder(root =>
        {
            string Try(Action<string> spoil)
            {
                var made = App(Path.Combine(root, "made", "iptv-dvr"), "1.1.0"); spoil(made);
                var zip = Path.Combine(root, "x.zip"); File.Delete(zip); ZipFile.CreateFromDirectory(made, zip, CompressionLevel.NoCompression, true); Directory.Delete(Path.Combine(root, "made"), true);
                var to = Path.Combine(root, "to");
                try { return Refused(() => AppUpdate.Unpack(zip, to, "win-x64")); } finally { if (Directory.Exists(to)) Directory.Delete(to, true); }
            }
            Require(Try(_ => { }) == "", "a good one was refused");
            Require(Try(made => File.Delete(Path.Combine(made, "tools", "ffmpeg", "ffmpeg.exe"))) == "update-damaged", "one without ffmpeg was accepted");
            Require(Try(made => File.WriteAllText(Path.Combine(made, AppUpdate.Marker), """{"system":"linux-x64","repository":"someone/iptv-dvr"}""")) == "update-damaged", "one for another system was accepted");
        }));
        yield return ("update-helper-is-made-from-an-installed-app-too", () => InFolder(root =>
        {
            // The installer leaves out the two scripts for a Windows service, though the app lists them.
            var app = App(Path.Combine(root, "app"), "1.0.0", "Install-Service.ps1", "runtimes/x.dll"); File.Delete(Path.Combine(app, "Install-Service.ps1"));
            var helper = Path.Combine(root, "helper"); AppUpdate.MakeHelper(app, helper);
            Require(File.Exists(Path.Combine(helper, "Dvr.Host.exe")) && File.Exists(Path.Combine(helper, "runtimes", "x.dll")) && !Directory.Exists(Path.Combine(helper, "tools")), "it isn't complete, or has more than it needs");
        }));
        yield return ("update-replaces-the-app-and-keeps-what-isnt-its-own", () => InFolder(root =>
        {
            var plan = Ready(root); var did = new List<string>();
            var outcome = UpdateSwap.Run(plan, new(_ => did.Add("end"), app => did.Add("start " + File.ReadAllText(Path.Combine(app, "Dvr.Host.dll"))), () => true));
            Require(outcome == UpdateSwap.Updated && string.Join(",", did) == "end,start 1.1.0", outcome + ": " + string.Join(",", did));
            Require(File.ReadAllText(Path.Combine(plan.App, "unins000.exe")) == "uninstaller" && File.ReadAllText(Path.Combine(plan.App, "wwwroot", "mine.txt")) == "mine" && File.Exists(Path.Combine(plan.App, "added.dll")), "files are missing");
            Require(Directory.GetDirectories(root).Length == 2 && File.ReadAllText(Path.Combine(plan.State, "dvr.sqlite3")) == "old database", "leftovers: " + string.Join(",", Directory.GetDirectories(root)));
            Require(UpdateSwap.Result(plan.State) is { State: UpdateSwap.Updated, From: "1.0.0", To: "1.1.0" }, "nobody is told");
        }));
        yield return ("update-that-doesnt-run-is-undone-with-its-database", () => InFolder(root =>
        {
            var plan = Ready(root); var did = new List<string>();
            var outcome = UpdateSwap.Run(plan, new(_ => did.Add("end"), app =>
            {
                var version = File.ReadAllText(Path.Combine(app, "Dvr.Host.dll")); did.Add("start " + version);
                if (version != "1.1.0") return;
                // The new version changes the database before it breaks down.
                File.WriteAllText(Path.Combine(plan.State, "dvr.sqlite3"), "new database"); File.Delete(Path.Combine(plan.State, "dvr.sqlite3-wal")); File.WriteAllText(Path.Combine(plan.State, "dvr.sqlite3-shm"), "new shm");
                File.WriteAllText(Path.Combine(plan.State, "config.json"), "new settings");
            }, () => false));
            Require(outcome == UpdateSwap.RolledBack && string.Join(",", did) == "end,start 1.1.0,end,start 1.0.0", outcome + ": " + string.Join(",", did));
            string State(string file) => File.Exists(Path.Combine(plan.State, file)) ? File.ReadAllText(Path.Combine(plan.State, file)) : "none";
            Require(State("dvr.sqlite3") == "old database" && State("dvr.sqlite3-wal") == "old wal" && State("dvr.sqlite3-shm") == "none" && State("config.json") == "old settings", "the old version gets the new database");
            Require(File.ReadAllText(Path.Combine(plan.App, "unins000.exe")) == "uninstaller" && !File.Exists(Path.Combine(plan.App, "added.dll")) && Directory.GetDirectories(root).Length == 2, "the old app isn't back as it was");
            Require(UpdateSwap.Warnings(plan.State, DateTimeOffset.UtcNow).Single().Text.Contains("1.1.0") && !UpdateSwap.Warnings(plan.State, DateTimeOffset.UtcNow.AddDays(8)).Any(), "the owner isn't told, or for ever");
        }));
        if (OperatingSystem.IsWindows())
        yield return ("update-that-cant-be-put-in-place-leaves-the-old-one-running", () => InFolder(root =>
        {
            var plan = Ready(root); var started = "";
            using (new FileStream(Path.Combine(plan.App, "Dvr.Host.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Require(UpdateSwap.Run(plan, new(_ => { }, app => started = File.ReadAllText(Path.Combine(app, "Dvr.Host.dll")), () => true, Tries: 2)) == UpdateSwap.NotStarted, "said it worked");
            Require(started == "1.0.0" && File.ReadAllText(Path.Combine(plan.State, "dvr.sqlite3")) == "old database" && Directory.GetDirectories(root).Length == 2, "the old one isn't as it was");
        }));
        yield return ("update-is-undone-though-an-earlier-one-left-folders-behind", () => InFolder(root =>
        {
            var plan = Ready(root); string failed = App(plan.App + AppUpdate.FailedEnding, "0.9.0"), old = App(plan.App + AppUpdate.OldEnding, "0.8.0");
            File.WriteAllText(Path.Combine(old, "holiday.ts"), "mine");
            var outcome = UpdateSwap.Run(plan, new(_ => { }, _ => { }, () => false, Tries: 2));
            Require(outcome == UpdateSwap.RolledBack && File.ReadAllText(Path.Combine(plan.App, "Dvr.Host.dll")) == "1.0.0", "the old version isn't back: " + outcome);
            Require(!Directory.Exists(failed) && File.ReadAllText(Path.Combine(old, "holiday.ts")) == "mine", "a file of the owner is gone, or the broken version stayed");
        }));
        if (OperatingSystem.IsWindows())
        yield return ("update-that-cant-be-undone-still-has-a-database-and-runs", () => InFolder(root =>
        {
            var plan = Ready(root); var started = new List<string>(); FileStream? held = null;
            try
            {
                var outcome = UpdateSwap.Run(plan, new(_ => { }, app => started.Add(File.ReadAllText(Path.Combine(app, "Dvr.Host.dll"))),
                    () => { held = new(Path.Combine(plan.State, "dvr.sqlite3-wal"), FileMode.Open, FileAccess.Read, FileShare.Read); return false; }, Tries: 2));
                Require(outcome == UpdateSwap.Stuck, "said " + outcome);
            }
            finally { held?.Dispose(); }
            Require(File.Exists(Path.Combine(plan.State, "dvr.sqlite3")), "the database is gone");
            Require(started.Count == 2, "no DVR is running, so nothing is recorded");
        }));
        yield return ("update-leaves-an-app-alone-that-has-the-database-or-recordings-in-it", () => InFolder(root =>
        {
            string app = Path.Combine(root, "app"), beside = Path.Combine(root, "app-data");
            Require(!AppUpdate.HoldsData(app, [beside, null, "", root]), "refused though everything is elsewhere");
            foreach (var inside in new[] { app, Path.Combine(app, "data"), Path.Combine(app, "a", "Recordings") + Path.DirectorySeparatorChar })
                Require(AppUpdate.HoldsData(app, [beside, inside]), "would move a live folder: " + inside);
        }));
        yield return ("update-waits-for-recordings", () => WithStore((store, now) =>
        {
            Require(AppUpdate.Busy(store, now) is null, "refused while nothing is on");
            Job(store, "later", "c", now + 3_600_000, now + 7_200_000); Require(AppUpdate.Busy(store, now) is null, "refused for a show in an hour");
            Job(store, "soon", "c", now + 600_000, now + 7_200_000); Require(AppUpdate.Busy(store, now) == "update-recording-soon", "a show would lose its start");
            store.Db.Execute("UPDATE jobs SET state='recording' WHERE id='soon'"); Require(AppUpdate.Busy(store, now) == "update-recording-now", "a recording would be cut");
        }));
    }
}
