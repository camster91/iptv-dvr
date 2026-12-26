using System.Diagnostics;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static R43Fixture;

// The DVR starts again after the computer went down in the middle of a recording.
internal static class InterruptedRecordingTests
{
    private static string AfterRestart(long pid, long startedMs, string path)
    {
        var result = "";
        WithStore((store, now) =>
        {
            Job(store, "j", "c", now - 7_200_000, now - 3_600_000, "recording");
            store.Db.Execute("""
                INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms,worker_state,worker_phase,worker_generation,child_pid,child_started_ms,child_path)
                VALUES('l','j',1,'active',?,'running','capturing',1,?,?,?)
                """, now - 7_200_000, pid, startedMs, path);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { { "Dvr:FfmpegPath", ShrinkTests.Tool("ffmpeg") ?? "ffmpeg" }, { "Dvr:FfprobePath", ShrinkTests.Tool("ffprobe") ?? "ffprobe" } }).Build();
            using var supervisor = new ProcessSupervisor();
            var recorder = new RecorderService(store, new StorageGate(store), supervisor, config, NullLogger<RecorderService>.Instance);
            recorder.StartAsync(default).GetAwaiter().GetResult();
            string State() => store.Db.Scalar<string>("SELECT state FROM ingest_leases WHERE id='l'")!;
            SpinWait.SpinUntil(() => State() is "released" or "lost", 15_000);
            result = State();
            recorder.StopAsync(default).GetAwaiter().GetResult();
        });
        return result;
    }

    // A finished file the database knows under another identity, as after going back to an older database.
    private static void OneBadRecording() => WithStore((store, now) =>
    {
        var media = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
        store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=1,quota_bytes=1073741824,root_volume=?,root_file_id=? WHERE id=1", media.Volume, media.FileId);
        Directory.CreateDirectory(Path.Combine(store.MediaRoot, "Other"));
        foreach (var id in new[] { "attached", "stuck" })
        {
            Job(store, id, "c", now - 7_200_000, now - 3_600_000, id == "stuck" ? "finalizing" : "partial");
            File.WriteAllText(Path.Combine(store.MediaRoot, "Other", id + ".mkv"), "someone else's");
            store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,?,?,?,'v','f',9,?,?)",
                "r-" + id, $".working/r-{id}/finalization/output.mkv", $"Other/{id}.mkv", id == "stuck" ? "registered" : "publishing", now, now);
        }
        Job(store, "next", "c", now - 1000, now + 60_000);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { { "Dvr:FfmpegPath", ShrinkTests.Tool("ffmpeg") ?? "ffmpeg" }, { "Dvr:FfprobePath", ShrinkTests.Tool("ffprobe") ?? "ffprobe" } }).Build();
        using var supervisor = new ProcessSupervisor();
        var recorder = new RecorderService(store, new StorageGate(store), supervisor, config, NullLogger<RecorderService>.Instance);
        recorder.StartAsync(default).GetAwaiter().GetResult();
        // The channel doesn't exist, so the booking fails; what counts is that the recorder got round to it.
        string State(string id) => store.Db.Scalar<string>("SELECT state FROM jobs WHERE id=?", id)!;
        SpinWait.SpinUntil(() => recorder.ExecuteTask!.IsCompleted || State("next") != "scheduled", 20_000);
        Require(!recorder.ExecuteTask!.IsCompleted, "the recorder stopped for good: " + recorder.ExecuteTask.Exception?.InnerException?.Message);
        Require(State("next") != "scheduled", "the next booking was never looked at");
        Require(State("attached") == "partial" && State("stuck") == "partial", $"left as {State("attached")} and {State("stuck")}");
        Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state<>'released'") == 0, "still holds everything up");
        Require(new[] { "attached", "stuck" }.All(id => File.ReadAllText(Path.Combine(store.MediaRoot, "Other", id + ".mkv")) == "someone else's"), "touched a file that isn't its own");
        recorder.StopAsync(default).GetAwaiter().GetResult();
    });

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("interrupted-recording-that-cannot-be-finished-never-stops-the-recorder", OneBadRecording);
        yield return ("interrupted-recording-that-never-got-to-go-on-is-kept", () => WithStore((store, now) =>
        {
            foreach (var id in new[] { "half", "none" }) Job(store, id, "c", now - 7_200_000, now - 1000);
            store.Db.Execute("UPDATE recordings SET has_media=1 WHERE id='r-half'");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { { "Dvr:FfmpegPath", ShrinkTests.Tool("ffmpeg") ?? "ffmpeg" }, { "Dvr:FfprobePath", ShrinkTests.Tool("ffprobe") ?? "ffprobe" } }).Build();
            using var supervisor = new ProcessSupervisor();
            var recorder = new RecorderService(store, new StorageGate(store), supervisor, config, NullLogger<RecorderService>.Instance);
            recorder.StartAsync(default).GetAwaiter().GetResult();
            string State(string id) => store.Db.Scalar<string>("SELECT j.state||' '||j.reason||' '||r.status FROM jobs j JOIN recordings r ON r.job_id=j.id WHERE j.id=?", id) ?? "";
            SpinWait.SpinUntil(() => State("half") != "" && State("none") != "", 15_000);
            recorder.StopAsync(default).GetAwaiter().GetResult();
            Require(State("none") == "missed airing-ended-before-start failed", "nothing saved: " + State("none"));
            Require(State("half") == "partial adjacent-recording-segment-playback partial", "half a show saved: " + State("half"));
        }));
        var ffmpeg = ShrinkTests.Tool("ffmpeg") ?? "ffmpeg";
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        yield return ("interrupted-recording-lets-go-when-another-program-has-its-number", () =>
        {
            using var other = Process.Start(new ProcessStartInfo(ShrinkTests.Tool("ffprobe") ?? "ffprobe", "-i -") { RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false })!;
            try
            {
                Require(!other.WaitForExit(300), "the stand-in program didn't stay up");
                var state = AfterRestart(other.Id, yesterday, ffmpeg);
                Require(state == "released", "the old recording still holds everything up: " + state);
                Require(!other.HasExited, "a program that isn't ours was stopped");
                // The same program and a start time that doesn't fit: that can't be told apart from ours, so nothing is touched.
                state = AfterRestart(other.Id, DateTimeOffset.UtcNow.AddSeconds(-30).ToUnixTimeMilliseconds(), other.MainModule!.FileName);
                Require(state == "lost" && !other.HasExited, "let go of a program that may be ours: " + state);
            }
            finally { if (!other.HasExited) other.Kill(); }
        });
        if (OperatingSystem.IsWindows())
            yield return ("interrupted-recording-lets-go-when-windows-itself-has-its-number", () =>
            {
                // Process 4 is Windows. Nobody may look at it, but nothing from before the computer started can still run.
                var before = DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64).AddHours(-1).ToUnixTimeMilliseconds();
                var state = AfterRestart(4, before, ffmpeg);
                Require(state == "released", "the old recording still holds everything up: " + state);
            });
    }
}
