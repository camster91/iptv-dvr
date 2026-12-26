using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static R43Fixture;

internal static class QuietTimeTests
{
    private const long Hour = 3_600_000;

    internal static IEnumerable<(string Name, Action Test)> Cases() => [("quiet-heavy-work-waits-until-nothing-records", HeavyWorkWaits)];

    // A finished recording with its file, as the recorder leaves it.
    internal static string Finished(DvrStore store, string id, long finishedMs, string? file = null)
    {
        var relative = "Other/" + id + ".mkv";
        var path = Path.Combine(store.MediaRoot, "Other", id + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (file is null) File.WriteAllText(path, "not really a video"); else File.Copy(file, path);
        var identity = OwnedFileDeletion.ReadFile(path);
        Job(store, id, "c", finishedMs - Hour, finishedMs, "complete");
        store.Db.Execute("UPDATE recordings SET finished_ms=?,has_media=1,published_path=?,published_volume=?,published_file_id=? WHERE job_id=?", finishedMs, relative, identity.Volume, identity.FileId, id);
        store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,?,?,'published',?,?,?,1,1)",
            "r-" + id, ".working/r-" + id + "/finalization/output.mkv", relative, identity.Volume, identity.FileId, new FileInfo(path).Length);
        return path;
    }

    private static void HeavyWorkWaits() => WithStore((store, now) =>
    {
        SeriesStationTests.Ready(store, now);
        using var supervisor = new ProcessSupervisor();
        var missing = Path.Combine(store.StateRoot, "no-such-program");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:FfmpegPath"] = missing, ["Dvr:FfprobePath"] = missing }).Build();
        var ads = new CommercialRemovalWorker(store, new StorageGate(store), supervisor, config, NullLogger<CommercialRemovalWorker>.Instance);
        // Without its programs a cut fails, which shows that it was started.
        bool Started(string id) { ads.ProcessNextAsync(missing, default).GetAwaiter().GetResult(); return store.Db.Scalar<long>("SELECT COUNT(*) FROM commercial_exports WHERE recording_id=?", "r-" + id) == 1; }
        Finished(store, "new", now - Hour);
        Job(store, "on", "c", now - 60_000, now + Hour, "recording");
        Require(!Started("new"), "ads were cut while a show was being recorded");
        store.Db.Execute("UPDATE jobs SET state='scheduled',start_ms=? WHERE id='on'", now + 300_000);
        Require(!Started("new"), "ads were cut just before a recording");
        store.Db.Execute("UPDATE jobs SET start_ms=? WHERE id='on'", now + 2 * Hour);
        Require(Started("new"), "nothing was recording, and the ads were left in");
        // A DVR that records all day still gets to it.
        store.Db.Execute("UPDATE jobs SET state='recording',start_ms=? WHERE id='on'", now - 60_000);
        Finished(store, "old", now - QuietTime.MostWaitMs - 1000);
        Require(Started("old"), "a busy DVR would never cut the ads");
        // The nightly copy waits as well, until five.
        var night = new DateTimeOffset(2026, 3, 4, 3, 30, 0, TimeSpan.FromHours(-5));
        store.Db.Execute("INSERT INTO database_care(id,ok_ms,since_ms) VALUES(1,?,1)", night.AddDays(-1).ToUnixTimeMilliseconds());
        Require(!NightlyCare.Due(store, night) && NightlyCare.Due(store, night.AddMinutes(100)), "the nightly copy didn't wait for a recording, or waited for ever");
    });
}
