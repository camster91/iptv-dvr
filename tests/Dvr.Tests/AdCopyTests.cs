using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static R43Fixture;

// The ad cutter from start to end, with the real ffmpeg. This test program stands in for Comskip.
internal static class AdCopyTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases() =>
    [
        ("ad-free-copy-that-wont-play-is-thrown-away", WontPlay),
        ("odd-amount-of-ads-is-only-marked", OnlyMarked),
        ("older-ad-free-copy-is-played-before-it-replaces-anything", EarlierCopies),
    ];

    internal sealed record Bench(DvrStore Store, long Now, CommercialRemovalWorker Worker, PlexExportWorker Plex, string PlexRoot, string Clip, string Detector)
    {
        internal string Add(string id, string? file = null) => QuietTimeTests.Finished(Store, id, Now - 3_600_000, file ?? Clip);
        internal void Step() => Worker.ProcessNextAsync(Detector, default).GetAwaiter().GetResult();
        internal void Deliver() => Plex.ExportAsync(default).GetAwaiter().GetResult();
        internal string? State(string id) => Store.Db.Scalar<string>("SELECT state FROM commercial_exports WHERE recording_id=?", "r-" + id);
        internal string[] InPlex() => Directory.GetFiles(PlexRoot, "*.mkv", SearchOption.AllDirectories);
    }

    internal static void With(Action<Bench> check, Func<string, CancellationToken, Task<bool?>>? plays = null)
    {
        var detector = Path.Combine(AppContext.BaseDirectory, "Dvr.Tests" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        if (ShrinkTests.Tool("ffmpeg") is not { } ffmpeg || ShrinkTests.Tool("ffprobe") is not { } ffprobe || !File.Exists(detector)) return;
        WithStore((store, now) =>
        {
            SeriesStationTests.Ready(store, now);
            var root = Path.GetFullPath(Path.Combine(store.StateRoot, "..", "plex")); Directory.CreateDirectory(root);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:PlexExportRoot"] = root, ["Dvr:FfmpegPath"] = ffmpeg, ["Dvr:FfprobePath"] = ffprobe }).Build();
            var media = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=1,quota_bytes=1073741824,root_volume=?,root_file_id=? WHERE id=1", media.Volume, media.FileId);
            using var supervisor = new ProcessSupervisor();
            var worker = new CommercialRemovalWorker(store, new StorageGate(store), supervisor, config, NullLogger<CommercialRemovalWorker>.Instance);
            if (plays is not null) worker.Plays = plays;
            var plex = new PlexExportWorker(store, new StorageGate(store), config, NullLogger<PlexExportWorker>.Instance);
            check(new(store, now, worker, plex, root, PlayTestTests.Clip(ffmpeg, Path.Combine(store.StateRoot, "clip.mkv"), 60), detector));
        });
    }

    private static void WontPlay()
    {
        var asked = new List<string>();
        With(bench =>
        {
            var original = bench.Add("show"); var before = File.ReadAllBytes(original);
            bench.Step();
            Require(asked.Count > 0 && asked.All(x => x.EndsWith(".mkv") && !x.EndsWith("show.mkv")), "the copy was never played");
            Require(bench.State("show") == "failed", "a copy that won't play is " + bench.State("show"));
            Require(Directory.GetFiles(Path.GetDirectoryName(original)!).Single() == original && File.ReadAllBytes(original).SequenceEqual(before), "the original changed, or a bad copy was left behind");
            bench.Deliver();
            Require(bench.InPlex() is [var file] && new FileInfo(file).Length == before.Length, "the library didn't get the full recording");
        }, (path, _) => { asked.Add(path); return Task.FromResult<bool?>(false); });
        With(bench =>
        {
            bench.Add("good"); bench.Step();
            Require(bench.State("good") == "published" && bench.Store.Db.Scalar<long>("SELECT play_tested FROM commercial_exports") == 1, "a good copy isn't used");
        });
    }

    // Far too much would go, even when Comskip is told to be careful: nothing is cut, the breaks become chapters.
    private static void OnlyMarked() => With(bench =>
    {
        var original = bench.Add("greedy", bench.Clip); bench.Step();
        Require(bench.State("greedy") == "published" && !File.Exists(original[..^4] + CommercialRemovalWorker.Suffix), "a doubtful cut was made: " + bench.State("greedy"));
        Require(new FileInfo(original[..^4] + CommercialRemovalWorker.MarkedSuffix).Length > new FileInfo(original).Length * 0.9, "something was cut");
        Require(bench.Store.Db.Scalar<string>("SELECT doubt FROM commercial_exports") == CommercialLearning.TooMuch, "it doesn't say why");
        Require(bench.Store.Db.Scalar<long>("SELECT COUNT(*) FROM commercial_history") == 0, "a doubtful cut teaches the next one");
        bench.Add("next"); bench.Step();
        Require(File.Exists(Path.Combine(Path.GetDirectoryName(original)!, "next" + CommercialRemovalWorker.Suffix)), "an ordinary one isn't cut any more");
    });

    // Copies made before this check existed.
    private static void EarlierCopies() => With(bench =>
    {
        void Copy(string id, byte[] bytes)
        {
            var original = bench.Add(id); bench.Deliver();
            var cut = original[..^4] + CommercialRemovalWorker.Suffix; File.WriteAllBytes(cut, bytes);
            var file = OwnedFileDeletion.ReadFile(cut);
            bench.Store.Db.Execute("INSERT INTO commercial_exports(recording_id,state,relative_path,file_volume,file_id,byte_length,attempt_version) VALUES(?,'published',?,?,?,?,99)",
                "r-" + id, "Other/" + Path.GetFileName(cut), file.Volume, file.FileId, bytes.Length);
        }
        long Free(string id) => bench.Store.Db.Scalar<long>("SELECT commercial_free FROM plex_exports WHERE recording_id=?", "r-" + id);
        var good = File.ReadAllBytes(bench.Clip); var bad = good.ToArray(); Array.Clear(bad, bad.Length / 4, bad.Length / 2);
        Copy("bad", bad); Copy("good", good);
        bench.Deliver();
        Require(Free("bad") == 0 && Free("good") == 0, "an unplayed copy took the place of the full recording");
        for (var i = 0; i < 4; i++) bench.Step();
        bench.Deliver();
        Require(Free("good") == 1, "a copy that plays never got used");
        Require(Free("bad") == 0, "a copy that won't play took the place of the full recording");
        // It is already in Plex, and won't play: the full recording may not be offered for deletion.
        bench.Store.Db.Execute("UPDATE plex_exports SET commercial_free=1");
        foreach (var id in new[] { "good", "bad" }) CleanupCandidates.NotePlexViews(bench.Store, "r-" + id, 1);
        Require(CleanupCandidates.IsCandidate(bench.Store, bench.PlexRoot, "r-good") && !CleanupCandidates.IsCandidate(bench.Store, bench.PlexRoot, "r-bad"), "the only good copy was offered for deletion");
    });
}
