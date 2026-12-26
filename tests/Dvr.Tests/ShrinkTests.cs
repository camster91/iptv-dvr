using System.Diagnostics;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static R43Fixture;

internal static class ShrinkTests
{
    internal static IEnumerable<(string, Action)> Cases()
    {
        yield return ("shrink-swaps-a-checked-smaller-file-and-keeps-the-original", Shrinks);
    }

    internal static string? Tool(string name)
    {
        // A folder to use can be named; otherwise the one the DVR itself would find.
        if (Environment.GetEnvironmentVariable("DVR_TEST_MEDIA_TOOLS") is not { Length: > 0 } tools) return MediaTools.Find(name);
        var path = Path.Combine(tools, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
        return File.Exists(path) ? path : null;
    }

    // Runs the real encoder on a short clip; skipped where no ffmpeg is at hand.
    private static void Shrinks()
    {
        if (Tool("ffmpeg") is not { } ffmpeg || Tool("ffprobe") is not { } ffprobe) return;
        WithStore((store, now) =>
        {
            var root = Path.Combine(store.StateRoot, "..", "plex"); root = Path.GetFullPath(root);
            Directory.CreateDirectory(root);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:PlexExportRoot"] = root, ["Dvr:FfmpegPath"] = ffmpeg, ["Dvr:FfprobePath"] = ffprobe, ["Dvr:ShrinkMinimumBytes"] = "1000" }).Build();
            var mediaId = OwnedFileDeletion.ReadDirectory(store.MediaRoot); var rootId = OwnedFileDeletion.ReadDirectory(root);
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=1,quota_bytes=1073741824,root_volume=?,root_file_id=? WHERE id=1", mediaId.Volume, mediaId.FileId);
            using var supervisor = new ProcessSupervisor();
            var worker = new ShrinkWorker(store, new StorageGate(store), supervisor, config, NullLogger<ShrinkWorker>.Instance, NullLogger<PlexExportWorker>.Instance);
            var plex = new PlexExportWorker(store, new StorageGate(store), config, NullLogger<PlexExportWorker>.Instance);
            plex.EnsureExportReceipts();
            void DeliverLong(string id, int seconds, params string[] codec)
            {
                var file = Path.Combine(root, id + ".mkv");
                var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false };
                foreach (var arg in (string[])["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25", "-f", "lavfi", "-i", "sine", "-t", seconds.ToString(), .. codec, "-c:a", "aac", file]) start.ArgumentList.Add(arg);
                using (var run = Process.Start(start)!) run.WaitForExit();
                var identity = OwnedFileDeletion.ReadFile(file);
                store.Db.Execute("INSERT INTO recordings(id,job_id,title,status) VALUES(?,?,'Clip','complete')", id, "j" + id);
                store.Db.Execute("INSERT INTO plex_exports VALUES(?,'delivered',?,?,?,'',?,?,?,'x',0,1)", id, rootId.Volume, rootId.FileId, id + ".mkv", identity.Volume, identity.FileId, new FileInfo(file).Length);
            }
            void Deliver(string id, params string[] codec) => DeliverLong(id, 8, codec);
            Deliver("big", "-c:v", "libx264", "-preset", "ultrafast", "-qp", "8");
            var before = File.ReadAllBytes(Path.Combine(root, "big.mkv"));
            string? Next() => worker.NextAsync(now, default).GetAwaiter().GetResult();
            Require(Next() is null, "it ran without being switched on");
            Helpers.Set(store, Helpers.Shrink, true);
            Job(store, "busy", "c", now, now + 1000, "recording");
            Require(Next() is null, "it started during a recording");
            store.Db.Execute("DELETE FROM jobs");
            Require(Next() == "staged", "not made smaller");
            Require(File.ReadAllBytes(Path.Combine(root, "big.mkv")).SequenceEqual(before), "the original changed before the swap");
            plex.ExportAsync(default).GetAwaiter().GetResult();
            var after = new FileInfo(Path.Combine(root, "big.mkv")).Length;
            var kept = Path.Combine(root, ".dvr-originals", "big.mkv.original");
            Require(after < before.Length * 0.8 && File.ReadAllBytes(kept).SequenceEqual(before), $"swap: {before.Length} to {after}");
            Require(MediaTool.Probe(supervisor, config, Path.Combine(root, "big.mkv"), default).GetAwaiter().GetResult() is { Picture.Codec: "hevc", Sound.Count: 1 }, "wrong format");
            Require(Next() is null, "shrunk twice");
            // The original goes only when asked, and only while the smaller one is really there.
            File.Move(Path.Combine(root, "big.mkv"), Path.Combine(root, "away.mkv"));
            try { ShrinkWorker.Remove(store, root, "big"); Require(false, "removed the last copy"); } catch (FindException) { }
            File.Move(Path.Combine(root, "away.mkv"), Path.Combine(root, "big.mkv"));
            ShrinkWorker.Remove(store, root, "big");
            Require(!File.Exists(kept) && File.Exists(Path.Combine(root, "big.mkv")), "approval did not work");
            Deliver("tight", "-c:v", "libx264", "-preset", "veryslow", "-crf", "40");
            Require(Next() == "not-smaller" && Directory.GetFiles(root, ".dvr-*").Length == 0, "a file that gained nothing was swapped or left behind");
            // Stopping the DVR for an update can't wait hours for this.
            DeliverLong("long", 240, "-c:v", "libx264", "-preset", "ultrafast", "-qp", "8");
            var running = Task.Run(async () => { using var work = store.Activity.TryEnter(out _); return await worker.NextAsync(now, default); });
            Require(SpinWait.SpinUntil(() => running.IsCompleted || Directory.GetFiles(root, ".dvr-*").Any(f => new FileInfo(f).Length > 0), 20_000) && !running.IsCompleted, "the long one finished too soon to test");
            var hold = store.Activity.BeginAsync(5000, 1000, default).GetAwaiter().GetResult();
            Require(running.GetAwaiter().GetResult() == "wait" && Directory.GetFiles(root, ".dvr-*").Length == 0, "half-made file left");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM plex_swaps WHERE recording_id='long'") == 0, "it would not be tried again");
            store.Activity.Release(hold.Id);
        });
    }
}
