using System.Diagnostics;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static R43Fixture;

internal static class RecordingJoinTests
{
    internal static IEnumerable<(string, Action)> Cases() =>
    [
        ("join-copies-only-matching-pieces", () =>
        {
            Require(Info(1280, 720).SameFormat(Info(1280, 720)), "the same format was not recognised");
            foreach (var other in new[] { Info(1920, 1080), Info(1280, 720, rate: 50), Info(1280, 720, setup: "y"), Info(1280, 720, channels: 6), Info(1280, 720, channels: 0) })
                Require(!Info(1280, 720).SameFormat(other), "pieces that differ would be copied together");
        }),
        ("join-brings-pieces-to-one-format", () =>
        {
            var graph = RecordingJoin.Graph([(Info(1920, 1080), 60), (Info(1280, 720, channels: 0), 12.5)], Info(1920, 1080));
            Require(graph.Split("scale=1920:1080").Length == 3 && graph.Contains("anullsrc=r=48000:cl=stereo:d=12.5") && graph.EndsWith("[v0][a0][v1][a1]concat=n=2:v=1:a=1[v][a]"), graph);
            Require(!RecordingJoin.Graph([(Info(1280, 720, channels: 0), 9)], Info(1280, 720, channels: 0)).Contains("[a"), "sound was invented");
        }),
        ("join-never-drops-part-of-a-show-or-holds-up-the-next", Joins),
    ];

    // Joins real clips; skipped where no ffmpeg is at hand.
    private static void Joins()
    {
        if (ShrinkTests.Tool("ffmpeg") is not { } ffmpeg || ShrinkTests.Tool("ffprobe") is not { } ffprobe) return;
        WithStore((store, now) =>
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:FfmpegPath"] = ffmpeg, ["Dvr:FfprobePath"] = ffprobe }).Build();
            var media = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=1,quota_bytes=1073741824,root_volume=?,root_file_id=? WHERE id=1", media.Volume, media.FileId);
            using var supervisor = new ProcessSupervisor();
            var worker = new RecordingJoin(store, new StorageGate(store), supervisor, config, NullLogger<RecordingJoin>.Instance);
            var clip = Path.Combine(store.StateRoot, "clip.ts");
            var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false };
            foreach (var arg in (string[])["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25", "-f", "lavfi", "-i", "sine", "-t", "8", "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-c:a", "aac", clip]) start.ArgumentList.Add(arg);
            using (var run = Process.Start(start)!) run.WaitForExit();
            // stretches: for each connection its files, where false is a file without a picture.
            string Recording(int order, params bool[][] stretches)
            {
                var id = Guid.NewGuid().ToString("N");
                Job(store, id, "c", now - 100_000, now - 50_000, "partial", title: "Show " + order);
                store.Db.Execute("UPDATE jobs SET reason='feed-fallback-segment-playback',recording_id=? WHERE id=?", id, id);
                store.Db.Execute("UPDATE recordings SET id=?,has_media=1,finished_ms=? WHERE job_id=?", id, now - 40_000 + order, id);
                for (var epoch = 0; epoch < stretches.Length; epoch++)
                    for (var n = 0; n < stretches[epoch].Length; n++)
                    {
                        var name = $".working/{id}/{epoch}/{n}.ts"; var path = Path.Combine(store.MediaRoot, name);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        if (stretches[epoch][n]) File.Copy(clip, path); else File.WriteAllBytes(path, new byte[50_000]);
                        var file = OwnedFileDeletion.ReadFile(path);
                        store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id) VALUES(?,?,?,?,?,8,?,?,?,?)",
                            Guid.NewGuid().ToString("N"), id, epoch, n, name, now, new FileInfo(path).Length, file.Volume, file.FileId);
                    }
                return id;
            }
            string? State(string id) => store.Db.Scalar<string>("SELECT state FROM recording_joins WHERE recording_id=?", id);
            string? Published(string id) => store.Db.Scalar<string>("SELECT published_path FROM recordings WHERE id=?", id);
            bool Next() => worker.NextAsync(default).GetAwaiter().GetResult();

            var gone = Recording(1, [true], [true]);
            var good = Recording(2, [true], [true]);
            File.Delete(Path.Combine(store.MediaRoot, $".working/{gone}/1/0.ts"));
            try { Next(); } catch (Exception ex) when (ex is IOException or InvalidDataException or System.ComponentModel.Win32Exception) { }
            Require(State(gone) is null && Published(gone) is null, "a recording with a missing file was joined");
            Require(Next() && Published(good) is not null, "one bad recording held up the next");
            // A whole stretch can't be read: the joined file would silently miss it.
            var part = Recording(3, [true, true], [false, false]);
            Next();
            Require(State(part) == "failed" && Published(part) is null, "a file that misses part of the show took the recording's place: " + State(part));
            // Only the file it looks at first is damaged.
            var middle = Recording(4, [true, true, false, true, true], [true]);
            Next();
            Require(State(middle) is not null, "not tried");
            // The usual way of making the file failed and left a broken one behind, or there was no room for it at the time.
            foreach (var (reason, whole) in new[] { ("finalization-validation-failed", true), ("deferred-finalization-failed", false), ("finalization-dvr-quota-exceeded", false), ("finalization-free-space-reserve-reached", false) })
            {
                var unfinished = Recording(10, [true, true]);
                store.Db.Execute("UPDATE jobs SET reason=? WHERE recording_id=?", reason, unfinished);
                if (!whole) store.Db.Execute("UPDATE recordings SET gap_count=1,coverage_uncertain=1 WHERE id=?", unfinished);
                var broken = $".working/{unfinished}/finalization/output.mkv"; var brokenPath = Path.Combine(store.MediaRoot, broken);
                Directory.CreateDirectory(Path.GetDirectoryName(brokenPath)!);
                File.WriteAllBytes(brokenPath, new byte[1000]);
                var file = OwnedFileDeletion.ReadFile(brokenPath);
                store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,?,'Other/x.mkv','failed',?,?,1000,?,?)", unfinished, broken, file.Volume, file.FileId, now, now);
                Require(Next() && Published(unfinished) is { } saved && File.Exists(Path.Combine(store.MediaRoot, saved)) && saved.Contains("(Partial)") != whole, $"{reason}: {State(unfinished)} {Published(unfinished)}");
                Require(!File.Exists(brokenPath), "the broken file is still there");
                Require(store.Db.Scalar<string>("SELECT r.status||' '||j.state FROM recordings r JOIN jobs j ON j.id=r.job_id WHERE r.id=?", unfinished) == (whole ? "complete complete" : "partial partial"), "wrong state for " + reason);
            }
            // An update is due: the join steps aside and is done later.
            var waits = Recording(5, [true], [true]);
            var hold = store.Activity.BeginAsync(1000, 30000, default).GetAwaiter().GetResult();
            Require(!Next() && State(waits) is null, "it carried on although the DVR was about to stop");
            store.Activity.Release(hold.Id);
            Require(Next() && Published(waits) is not null, "not picked up again");
        });
    }

    private static MediaInfo Info(int width, int height, double rate = 25, string setup = "x", int channels = 2) =>
        new(60, new("h264", width, height, "yuv420p", rate, false, setup), channels == 0 ? [] : [new("aac", 48000, channels, "")]);
}
