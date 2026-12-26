using System.Security.Cryptography;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

internal static class CommercialRemovalSmoke
{
    internal static async Task Run(string root, string clip, string comskip, string ffmpeg, string ffprobe)
    {
        if (Directory.Exists(root) || Environment.GetEnvironmentVariable("DVR_STATE_ROOT") is not null
            || Environment.GetEnvironmentVariable("DVR_MEDIA_ROOT") is not null)
            throw new InvalidOperationException("The commercial smoke test requires fresh fixture roots.");
        var media = Path.Combine(root, "media");
        var other = Path.Combine(media, "Other");
        Directory.CreateDirectory(other);
        var testDetector = Environment.ProcessPath!;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Dvr:MediaRoot"] = media,
            ["Dvr:StateRoot"] = Path.Combine(root, "state"),
            ["Dvr:ComskipPath"] = testDetector,
            ["Dvr:FfmpegPath"] = ffmpeg,
            ["Dvr:FfprobePath"] = ffprobe
        }).Build();
        using var store = new DvrStore(config);
        using var supervisor = new ProcessSupervisor();
        var worker = new CommercialRemovalWorker(store, new StorageGate(store), supervisor, config,
            NullLogger<CommercialRemovalWorker>.Instance);
        var rootId = OwnedFileDeletion.ReadDirectory(media);
        store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=1073741824,root_volume=?,root_file_id=? WHERE id=1",
            rootId.Volume, rootId.FileId);

        var positive = AddRecording("positive", "growing");
        var originalBytes = SHA256.HashData(File.ReadAllBytes(positive));
        var output = Path.Combine(other, "positive" + CommercialRemovalWorker.Suffix);
        await worker.ProcessNextAsync(testDetector, default);
        Check(State("positive") is null, "A growing recording was processed.");
        store.Db.Execute("UPDATE recordings SET status='partial' WHERE id='positive'");
        var interrupted = Path.Combine(other, ".commercial-interrupted.mkv");
        File.WriteAllText(interrupted, "interrupted export");
        var interruptedIdentity = OwnedFileDeletion.ReadFile(interrupted);
        store.Db.Execute("INSERT INTO commercial_exports(recording_id,state,relative_path,staging_path,file_volume,file_id) VALUES('positive','writing',?,?,?,?)",
            "Other/" + Path.GetFileName(output), "Other/" + Path.GetFileName(interrupted), interruptedIdentity.Volume, interruptedIdentity.FileId);
        store.Db.Execute("UPDATE settings SET quota_bytes=1 WHERE id=1");
        await worker.ProcessNextAsync(testDetector, default);
        Check(State("positive") == "waiting-storage" && !File.Exists(interrupted) && !File.Exists(output),
            "The interrupted copy did not recover to a storage wait.");
        Check(originalBytes.SequenceEqual(SHA256.HashData(File.ReadAllBytes(positive))), "Storage recovery changed the original.");
        var originalLength = new FileInfo(positive).Length;
        var larger = AddRecording("larger", "complete", originalLength * 4);
        store.Db.Execute("UPDATE recordings SET finished_ms=0 WHERE id='larger'");
        store.Db.Execute("INSERT INTO commercial_exports(recording_id,state) VALUES('larger','waiting-storage')");
        var enoughForSmaller = StorageGate.MeasureUsed(media) + originalLength * 3;
        store.Db.Execute("UPDATE settings SET quota_bytes=? WHERE id=1", enoughForSmaller);
        await worker.StartAsync(default);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            while (State("positive") is "waiting-storage" or "writing") await Task.Delay(100, deadline.Token);
        }
        finally { await worker.StopAsync(default); }
        Check(State("positive") == "published" && File.Exists(output), "The large export blocked a smaller cut copy: " + State("positive"));
        Check(State("larger") == "waiting-storage" && File.Exists(larger), "The large export should still be waiting.");
        store.Db.Execute("UPDATE recordings SET status='failed' WHERE id='larger'");
        store.Db.Execute("UPDATE settings SET quota_bytes=2147483648 WHERE id=1");
        Check(originalBytes.SequenceEqual(SHA256.HashData(File.ReadAllBytes(positive))), "The original changed.");
        var firstExport = OwnedFileDeletion.ReadFile(output);
        await worker.ProcessNextAsync(testDetector, default);
        Check(firstExport == OwnedFileDeletion.ReadFile(output), "A repeated scan replaced the export.");

        var negative = AddRecording("clean", "complete");
        await worker.ProcessNextAsync(comskip, default);
        Check(State("clean") == "no-cuts" && File.Exists(negative), "Real Comskip's no-commercial result was mishandled.");

        var invalid = AddRecording("invalid", "complete");
        await worker.ProcessNextAsync(testDetector, default);
        Check(State("invalid") == "failed" && File.Exists(invalid), "An invalid cut list was accepted.");
        store.Db.Execute("UPDATE recordings SET status='partial',finished_ms=0 WHERE id='invalid'");
        var previousFailure = AddRecording("legacy-failure", "partial");
        var previousBytes = SHA256.HashData(File.ReadAllBytes(previousFailure));
        store.Db.Execute("INSERT INTO commercial_exports(recording_id,state) VALUES('legacy-failure','failed')");
        await worker.ProcessNextAsync(testDetector, default);
        Check(State("legacy-failure") == "published", "An older failure on a partial capture was not retried.");
        Check(previousBytes.SequenceEqual(SHA256.HashData(File.ReadAllBytes(previousFailure))), "Retry changed the original capture.");

        AddRecording("eager", "complete");
        await worker.ProcessNextAsync(testDetector, default);
        Check(State("eager") == "published", "A cut that took too much wasn't tried again more carefully.");
        Check(store.Db.Scalar<string>("SELECT setting FROM commercial_outcomes WHERE recording_id='eager'") == "Gentle", "How the show came out wasn't remembered.");

        Check(Directory.GetFiles(other).Length == 9, "An unexpected output or staging file remains.");
        Console.WriteLine("Commercial smoke passed: smaller export unblocked, storage wait retried, interrupted staging reclaimed, original unchanged, duplicate skipped, no-cuts and invalid EDL handled, legacy partial failure retried.");

        string? State(string id) => store.Db.Scalar<string>("SELECT state FROM commercial_exports WHERE recording_id=?", id);

        string AddRecording(string id, string status, long? fixtureLength = null)
        {
            var path = Path.Combine(other, id + ".mkv");
            var relative = "Other/" + id + ".mkv";
            if (fixtureLength is long length)
            {
                using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write);
                file.SetLength(length);
            }
            else File.Copy(clip, path);
            var identity = OwnedFileDeletion.ReadFile(path);
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media,published_path,published_volume,published_file_id) VALUES(?,?,?,?,1,1,?,?,?)",
                id, "job-" + id, id, status, relative, identity.Volume, identity.FileId);
            store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,?,?,'published',?,?,?,1,1)",
                id, ".working/" + id + "/finalization/output.mkv", relative, identity.Volume, identity.FileId, new FileInfo(path).Length);
            return path;
        }
    }

    // Runs the real worker over copies of real recordings. A file whose cut copy sits beside it counts as
    // history; the others are cut in the order given. Prints what was kept.
    internal static async Task Replay(string root, string comskip, string ffmpeg, string ffprobe, string[] files)
    {
        if (Directory.Exists(root)) throw new InvalidOperationException("The replay needs a fresh folder.");
        var media = Path.Combine(root, "media");
        var other = Path.Combine(media, "Other");
        Directory.CreateDirectory(other);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Dvr:MediaRoot"] = media, ["Dvr:StateRoot"] = Path.Combine(root, "state"), ["Dvr:ComskipPath"] = comskip,
            ["Dvr:FfmpegPath"] = ffmpeg, ["Dvr:FfprobePath"] = ffprobe
        }).Build();
        using var store = new DvrStore(config);
        using var supervisor = new ProcessSupervisor();
        var worker = new CommercialRemovalWorker(store, new StorageGate(store), supervisor, config, NullLogger<CommercialRemovalWorker>.Instance);
        var rootId = OwnedFileDeletion.ReadDirectory(media);
        store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=?,root_volume=?,root_file_id=? WHERE id=1",
            200L << 30, rootId.Volume, rootId.FileId);
        var order = 0;
        foreach (var file in files.OrderByDescending(HasCut))
        {
            var id = "r" + ++order;
            var title = Path.GetFileName(file).Split(" - ")[0];
            var path = Path.Combine(other, id + ".mkv");
            File.Copy(file, path);
            var identity = OwnedFileDeletion.ReadFile(path);
            store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES(?,'channel',?,1,2,'complete',?,1)", "job-" + id, title, id);
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media,published_path,published_volume,published_file_id) VALUES(?,?,?,'complete',?,1,?,?,?)",
                id, "job-" + id, title, order, "Other/" + id + ".mkv", identity.Volume, identity.FileId);
            store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,?,?,'published',?,?,?,1,1)",
                id, ".working/" + id + "/finalization/output.mkv", "Other/" + id + ".mkv", identity.Volume, identity.FileId, new FileInfo(path).Length);
            if (HasCut(file))
            {
                var cut = Path.Combine(other, id + CommercialRemovalWorker.Suffix);
                File.Copy(file[..^4] + CommercialRemovalWorker.Suffix, cut);
                var cutId = OwnedFileDeletion.ReadFile(cut);
                store.Db.Execute("INSERT INTO commercial_exports(recording_id,state,relative_path,file_volume,file_id,byte_length,attempt_version) VALUES(?,'published',?,?,?,?,5)",
                    id, "Other/" + Path.GetFileName(cut), cutId.Volume, cutId.FileId, new FileInfo(cut).Length);
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await worker.ProcessNextAsync(comskip, default);
            var row = store.Db.Query("SELECT duration,kept,keep_ranges FROM commercial_history WHERE recording_id=?", id).SingleOrDefault();
            Console.WriteLine($"{id} {Path.GetFileName(file)}: {(HasCut(file) ? "learned" : "cut")} state={store.Db.Scalar<string>("SELECT state FROM commercial_exports WHERE recording_id=?", id)} "
                + $"kept={Convert.ToDouble(row?["kept"]):0} of {Convert.ToDouble(row?["duration"]):0} s in {clock.Elapsed.TotalSeconds:0} s [{row?["keep_ranges"]}]");
            foreach (var logo in store.Db.Query("SELECT logo_key,reliability,uses FROM commercial_logos"))
                Console.WriteLine($"   logo {logo["logo_key"]} reliability={logo["reliability"]:0.00} uses={logo["uses"]}");
        }

        static bool HasCut(string file) => File.Exists(file[..^4] + CommercialRemovalWorker.Suffix);
    }

    internal static int SupplyCuts(string outputArg, string nameArg, string input)
    {
        if (!outputArg.StartsWith("--output=", StringComparison.Ordinal)) return 2;
        var path = Path.Combine(outputArg[9..], nameArg["--output-filename=".Length..] + ".edl");
        // A second look at the cut copy finds nothing more.
        if (!path.EndsWith("analysis.edl", StringComparison.Ordinal)) { File.WriteAllText(path, ""); return 0; }
        // This show is cut far too short unless the detector is told to be careful.
        var careful = File.ReadLines(Path.Combine(outputArg[9..], "comskip.ini")).Contains("global_threshold=1.3");
        File.WriteAllText(path, Path.GetFileName(input) switch { "invalid.mkv" => "999 0 0\n", "eager.mkv" when !careful => "5 300 0\n", "greedy.mkv" => "5 25 0\n30 58 0\n", _ => "10 25 0\n35 40 3\n" });
        return 1;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
