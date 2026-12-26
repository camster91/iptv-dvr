using Dvr.Host;

internal static class CommercialComposeTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("commercial-second-pass-maps-back-to-source", () =>
        {
            // Source keeps [10,40) and [100,160): cut timeline 0-30 then 30-90.
            var composed = CommercialRemovalWorker.ComposeKeepRanges([(10, 40), (100, 160)], [(0, 20), (50, 90)]);
            if (composed.Count != 2) throw new Exception($"expected 2 ranges, got {composed.Count}");
            if (Math.Abs(composed[0].Start - 10) > 1e-6 || Math.Abs(composed[0].End - 30) > 1e-6) throw new Exception("range 0 wrong");
            if (Math.Abs(composed[1].Start - 120) > 1e-6 || Math.Abs(composed[1].End - 160) > 1e-6) throw new Exception("range 1 wrong");
            // A second-pass keep range straddling a first-pass boundary splits across both source ranges.
            var split = CommercialRemovalWorker.ComposeKeepRanges([(10, 40), (100, 160)], [(25, 35)]);
            if (split.Count != 2 || Math.Abs(split[0].Start - 35) > 1e-6 || Math.Abs(split[1].End - 105) > 1e-6) throw new Exception("split wrong");
        });
        yield return ("commercial-pass-that-finds-nothing-reuses-no-earlier-cuts", () => R43Fixture.WithStore((store, _) =>
        {
            // A stand-in detector: finds a break the first time, and writes nothing at all the second time.
            var scratch = Path.Combine(store.StateRoot, "pass test"); Directory.CreateDirectory(scratch);
            var detector = TestFolders.Script(store.StateRoot, "detector", "@echo off\r\nif exist done.flag exit /b 0\r\necho x>done.flag\r\nfor %%a in (%*) do set last=%%a\r\n" +
                ":next\r\nif \"%~1\"==\"--output-filename\" set name=%~2\r\nif \"%~1\"==\"\" goto write\r\nshift\r\ngoto next\r\n:write\r\necho 10.00 20.00 0 >%name%.edl\r\nexit /b 1\r\n",
                "[ -e done.flag ] && exit 0\ntouch done.flag\nfor a in \"$@\"; do [ \"$before\" = --output-filename ] && name=$a; case $a in --output-filename=*) name=${a#*=};; esac; before=$a; done\n" +
                "echo '10.00 20.00 0' > \"$name.edl\"\nexit 1\n");
            using var supervisor = new ProcessSupervisor();
            var worker = new CommercialRemovalWorker(store, new StorageGate(store), supervisor,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CommercialRemovalWorker>.Instance);
            List<(double Start, double End)> Pass(string name) =>
                worker.DetectSecondPass(detector, "x.ini", scratch, "cut.mkv", 100, default, name).GetAwaiter().GetResult();
            var first = Pass("analysis2");
            R43Fixture.Require(first.SequenceEqual([(0d, 10d), (20d, 100d)]), "first pass: " + string.Join(";", first));
            R43Fixture.Require(Pass("analysis3").Count == 0, "earlier cuts applied to a different cut copy");
        }));
        yield return ("commercial-strange-unfinished-copy-does-not-stop-the-queue", () => R43Fixture.WithStore((store, _) =>
        {
            var root = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=1048576,root_volume=?,root_file_id=? WHERE id=1", root.Volume, root.FileId);
            Directory.CreateDirectory(Path.Combine(store.MediaRoot, "Other"));
            var file = Path.Combine(store.MediaRoot, "Other", "half.mkv");
            File.WriteAllText(file, "someone else's");
            store.Db.Execute("INSERT INTO commercial_exports(recording_id,state,relative_path,staging_path,file_volume,file_id) VALUES('r','writing','Other/cut.mkv','Other/half.mkv',?,'0')", root.Volume);
            using var supervisor = new ProcessSupervisor();
            var worker = new CommercialRemovalWorker(store, new StorageGate(store), supervisor,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CommercialRemovalWorker>.Instance);
            worker.ProcessNextAsync("none.exe", default).GetAwaiter().GetResult();
            R43Fixture.Require(store.Db.Scalar<string>("SELECT state FROM commercial_exports") == "failed" && File.Exists(file), "queue still held, or the strange file was deleted");
        }));
    }
}
