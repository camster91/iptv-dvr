using System.Diagnostics;
using System.Text.Json;
using Dvr.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static R43Fixture;

internal static class AdChaptersTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases() => [("ad-breaks-become-chapters-and-nothing-is-cut", Marks)];

    // Runs the real ffmpeg; this test program stands in for Comskip and finds ads at 10-25 and 35-40 seconds.
    private static void Marks()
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
            var plex = new PlexExportWorker(store, new StorageGate(store), config, NullLogger<PlexExportWorker>.Instance);
            var clip = PlayTestTests.Clip(ffmpeg, Path.Combine(store.StateRoot, "clip.mkv"), 60);
            JsonElement Look(string file)
            {
                var start = new ProcessStartInfo(ffprobe) { UseShellExecute = false, RedirectStandardOutput = true };
                foreach (var arg in (string[])["-v", "error", "-show_chapters", "-show_format", "-of", "json", file]) start.ArgumentList.Add(arg);
                using var run = Process.Start(start)!; return JsonDocument.Parse(run.StandardOutput.ReadToEnd()).RootElement;
            }
            string Chapters(string file) => string.Join(" ", Look(file).GetProperty("chapters").EnumerateArray().Select(c =>
                $"{c.GetProperty("tags").GetProperty("title").GetString()}@{double.Parse(c.GetProperty("start_time").GetString()!, System.Globalization.CultureInfo.InvariantCulture):0}"));
            string List(string filter) => JsonSerializer.Serialize(((IValueHttpResult)RecordingListPages.Recordings(store.Db, filter, null, null, null, null)).Value);

            Require(!Helpers.On(store, Helpers.Chapters), "ads that used to be cut would suddenly stay in");
            Helpers.Set(store, Helpers.Chapters, true);
            var original = QuietTimeTests.Finished(store, "show", now - 3_600_000, clip);
            var before = File.ReadAllBytes(original);
            worker.ProcessNextAsync(detector, default).GetAwaiter().GetResult();
            var marked = original[..^4] + CommercialRemovalWorker.MarkedSuffix;
            Require(File.Exists(marked), "no marked copy: " + store.Db.Scalar<string>("SELECT state FROM commercial_exports"));
            Require(Chapters(marked) == "Part 1@0 Ad break 1@10 Part 2@25 Ad break 2@35 Part 3@40", "the chapters are " + Chapters(marked));
            var length = double.Parse(Look(marked).GetProperty("format").GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            Require(Math.Abs(length - 60) < 1, $"something was cut: {length} seconds are left");
            Require(File.ReadAllBytes(original).SequenceEqual(before), "the original changed");

            // The list doesn't call it ad-free, and the library gets the copy with the chapters.
            Require(List("all").Contains("\"commercial_state\":\"marked\"") && !List("commercials-removed").Contains("r-show"), "the list says the ads were removed");
            plex.ExportAsync(default).GetAwaiter().GetResult();
            var delivered = Directory.GetFiles(root, "*.mkv", SearchOption.AllDirectories);
            Require(delivered.Length == 1 && Chapters(delivered[0]).Contains("Ad break 2"), "the library got a copy without chapters");

            // Switched off, the next one is cut as before.
            Helpers.Set(store, Helpers.Chapters, false);
            var second = QuietTimeTests.Finished(store, "next", now - 3_600_000, clip);
            worker.ProcessNextAsync(detector, default).GetAwaiter().GetResult();
            Require(File.Exists(second[..^4] + CommercialRemovalWorker.Suffix) && List("commercials-removed").Contains("r-next"), "cutting no longer works");
        });
    }
}
