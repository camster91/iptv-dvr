using System.Diagnostics;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class PlayTestTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases() => [("play-test-finds-a-file-that-will-not-play-and-records-it-again", Finds)];

    // A short clip made with the real ffmpeg.
    internal static string Clip(string ffmpeg, string file, int seconds)
    {
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false };
        foreach (var arg in (string[])["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25", "-f", "lavfi", "-i", "sine", "-t", seconds.ToString(),
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-c:a", "aac", file]) start.ArgumentList.Add(arg);
        using var run = Process.Start(start)!; run.WaitForExit();
        return file;
    }

    // Runs the real player on short clips; skipped where no ffmpeg is at hand.
    private static void Finds()
    {
        if (ShrinkTests.Tool("ffmpeg") is not { } ffmpeg || ShrinkTests.Tool("ffprobe") is not { } ffprobe) return;
        WithStore((store, now) =>
        {
            const long hour = 3_600_000;
            SeriesStationTests.Ready(store, now);
            using var supervisor = new ProcessSupervisor();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:FfmpegPath"] = ffmpeg, ["Dvr:FfprobePath"] = ffprobe }).Build();
            var clip = Clip(ffmpeg, Path.Combine(store.StateRoot, "clip.mkv"), 60);
            // Half of it is rubbish, as after a disk fault.
            var holed = Path.Combine(store.StateRoot, "holed.mkv"); var bytes = File.ReadAllBytes(clip);
            Array.Clear(bytes, bytes.Length / 4, bytes.Length / 2); File.WriteAllBytes(holed, bytes);
            void Checked(string id) => store.Db.Execute("INSERT INTO recording_checks(recording_id,checked_ms) VALUES(?,1)", "r-" + id);
            void Test() => PlayTest.NextAsync(store, supervisor, config, now, default).GetAwaiter().GetResult();
            string? Code(string id) => store.Db.Scalar<string>("SELECT code FROM recording_checks WHERE recording_id=?", "r-" + id);
            long Tested() => store.Db.Scalar<long>("SELECT COUNT(*) FROM recording_checks WHERE play_tested=1");

            QuietTimeTests.Finished(store, "good", now - 2 * hour, clip); Checked("good");
            Job(store, "on", "c", now - 60_000, now + hour, "recording");
            Test(); Require(Tested() == 0, "read a whole file while a show was being recorded");
            store.Db.Execute("DELETE FROM jobs WHERE id='on'");
            Test(); Require(Tested() == 1 && Code("good") is null, "a good file was called broken");

            QuietTimeTests.Finished(store, "holed", now - 2 * hour, holed); Checked("holed");
            Test(); Require(Tested() == 2 && Code("holed") == ShowCheck.WontPlay, "a file that is half rubbish passed");
            QuietTimeTests.Finished(store, "rubbish", now - 2 * hour); Checked("rubbish");
            Test(); Require(Code("rubbish") == ShowCheck.WontPlay, "a file that is no video passed");
            Require(ShowCheck.Text(ShowCheck.WontPlay, null).Contains("play"), "no words for it");

            // The next showing is booked for it, as for any other failed recording.
            foreach (var id in new[] { "good", "holed" })
            {
                store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,identity,category) VALUES(?,'c',?,?,?,'provisional','series')", "p-" + id, id, now - 3 * hour, now - 2 * hour);
                store.Db.Execute("UPDATE jobs SET programme_id=? WHERE id=?", "p-" + id, id);
            }
            Require(Redo.Wanting(store, now).SequenceEqual(["r-holed"]), "it isn't recorded again: " + string.Join(",", Redo.Wanting(store, now)));
        });
    }
}
