using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Dvr.Host;

// Measures the ad cutter on real recordings whose breaks were written down by eye. Not part of the test run:
// Dvr.Tests --ads-accuracy <folder>. The folder holds labels.txt, names.txt, sound in pcm/<id>.pcm (8 kHz, mono)
// and Comskip's own report in base/<id>/, plus base.ini and tools/comskip.exe to look at that report again.
// Recordings with a pcm/<id>-cut.pcm count as history. Nothing else is read.
internal static class AdAccuracy
{
    private sealed record Label(List<(double Start, double End)> Ads, List<(double Start, double End)> Neither);

    internal static void Run(string folder)
    {
        var names = File.ReadLines(Path.Combine(folder, "names.txt")).Select(x => x.Split('|')).ToDictionary(x => x[0], x => x[1]);
        var labels = File.ReadLines(Path.Combine(folder, "labels.txt")).Where(x => x.Contains('|') && x[0] != '#').Select(x => x.Split('|')).ToDictionary(x => x[0].Trim(), x => new Label(Spans(x[1]), Spans(x[2])));
        uint[] Sound(string id)
        {
            string pcm = Path.Combine(folder, "pcm", id + ".pcm"), print = pcm[..^4] + ".print";
            if (File.Exists(print)) return MemoryMarshal.Cast<byte, uint>(File.ReadAllBytes(print)).ToArray();
            var sound = AudioFingerprint.Compute(MemoryMarshal.Cast<byte, short>(File.ReadAllBytes(pcm)));
            File.WriteAllBytes(print, MemoryMarshal.AsBytes<uint>(sound).ToArray());
            return sound;
        }
        bool Has(string id) => File.Exists(Path.Combine(folder, "pcm", id + ".pcm"));
        var history = names.Keys.Where(id => Has(id) && Has(id + "-cut")).AsParallel().WithDegreeOfParallelism(3).Select(id =>
        {
            var sound = Sound(id);
            return (Id: id, Known: new CommercialLearning.Known(sound, CommercialLearning.RecoverKeep(Sound(id + "-cut"), sound)), Length: sound.Length / (double)AudioFingerprint.FramesPerSecond);
        }).ToArray();
        Console.WriteLine($"{labels.Count} recordings with known breaks, {history.Length} earlier cuts to learn from. Seconds of ads left in / seconds of show lost.");
        var totals = new Dictionary<string, (double Left, double Lost)>(); double allAds = 0, allShow = 0;
        // One at a time takes minutes, and the sums are added up under a lock.
        Parallel.ForEach(labels, new ParallelOptions { MaxDegreeOfParallelism = 4 }, item =>
        {
            var (id, label) = item;
            var edl = Path.Combine(folder, "base", id, "analysis.edl");
            if (!File.Exists(edl) || !Has(id)) { Console.WriteLine($"{id} not ready"); return; }
            var sound = Sound(id); var duration = sound.Length / (double)AudioFingerprint.FramesPerSecond;
            var floor = CommercialLearning.MinimumKeptFraction * Math.Min(duration, 1800);
            var others = history.Where(x => x.Id != id).ToArray();
            var raw = CommercialRemovalWorker.ReadKeepRanges(File.ReadAllLines(edl), duration + 1, anyLength: true);
            if (raw.Count == 0) raw = [(0, duration)];
            var expected = CommercialLearning.Expected(others.Where(x => names[x.Id] == names[id]).Select(x => (x.Length, CommercialLearning.Length(x.Known.Keep), 0.6 * Math.Min(x.Length, 1800))).ToArray(), duration);
            var logo = LogoTrack.Read(Path.Combine(folder, "base", id, "analysis.csv"));
            var old = CommercialLearning.Improve(raw, duration, floor, CommercialLearning.Count(sound, raw, others.Select(x => x.Known)), expected, logo);
            // All of this history was cut by an earlier version, so it can only say that too little was found.
            string? Doubt(List<(double Start, double End)> keep) => CommercialLearning.Doubt(keep, duration, floor, expected, null) == CommercialLearning.TooLittle ? CommercialLearning.TooLittle : CommercialLearning.Doubt(keep, duration, floor, null, null);
            // A new channel, so the ways stand in their starting order.
            var ways = CommercialWays.Extra.Select(way => LookAgain(folder, id, way, duration)).Where(x => x.Count > 0).Select(x => CommercialWays.KeepEnds(x, raw)).Append(raw).ToList();
            var votes = CommercialLearning.Count(sound, ways[0], others.Select(x => x.Known));
            var results = ways.Select(x => CommercialLearning.Improve(x, duration, floor, votes, expected, logo)).ToList();
            var chosen = results.Find(x => Doubt(x) is null) ?? results[0];
            var line = $"{id} {names[id],-40} ads {CommercialLearning.Length(label.Ads),4:0}  usual {expected,5:0}";
            void Score(string name, List<(double Start, double End)> keep)
            {
                var (left, lost) = Compare(keep, label, duration);
                lock (totals) totals[name] = totals.TryGetValue(name, out var sum) ? (sum.Left + left, sum.Lost + lost) : (left, lost);
                line += $" | {name} {left:0}/{lost:0}";
            }
            Score("comskip", raw); Score("before", old); Score("now", chosen);
            line += " | " + (Doubt(chosen) ?? "cut");
            Console.WriteLine(line);
            lock (totals) { allAds += CommercialLearning.Length(label.Ads); allShow += duration - CommercialLearning.Length(label.Ads) - CommercialLearning.Length(label.Neither); }
        });
        foreach (var (name, sum) in totals) Console.WriteLine($"{name}: {sum.Left:0} s of ads left in ({100 * sum.Left / allAds:0.0}% of {allAds:0} s), {sum.Lost:0} s of show lost ({100 * sum.Lost / allShow:0.0}% of {allShow:0} s)");
    }

    // The same second look the worker takes, from the same report.
    private static List<(double Start, double End)> LookAgain(string folder, string id, CommercialWays.Way way, double duration)
    {
        var output = Path.GetFullPath(Path.Combine(folder, "rerun", id + "-" + way.Name)); var edl = Path.Combine(output, "way.edl");
        if (!File.Exists(edl))
        {
            Directory.CreateDirectory(output);
            var ini = Path.Combine(output, "way.ini");
            File.WriteAllLines(ini, CommercialWays.Settings(File.ReadAllLines(Path.Combine(folder, "base.ini")), way));
            var start = new ProcessStartInfo(Path.GetFullPath(Path.Combine(folder, "tools", "comskip.exe"))) { WorkingDirectory = output, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "--quiet", "--ini=" + ini, "--output=" + output, "--output-filename=way", Path.GetFullPath(Path.Combine(folder, "base", id, "analysis.csv")) }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            process.ErrorDataReceived += (_, _) => { }; process.BeginErrorReadLine();
            process.StandardOutput.ReadToEnd(); process.WaitForExit();
        }
        return File.Exists(edl) ? CommercialRemovalWorker.ReadKeepRanges(File.ReadAllLines(edl), duration + 1, anyLength: true) : [];
    }

    private static (double Left, double Lost) Compare(List<(double Start, double End)> keep, Label label, double duration)
    {
        static bool In(double at, List<(double Start, double End)> spans) => spans.Any(x => x.Start <= at && at < x.End);
        double left = 0, lost = 0;
        for (var at = 0.25; at < duration; at += 0.5)
        {
            if (In(at, label.Neither)) continue;
            var ad = In(at, label.Ads); var kept = In(at, keep);
            if (ad && kept) left += 0.5; else if (!ad && !kept) lost += 0.5;
        }
        return (left, lost);
    }

    private static List<(double Start, double End)> Spans(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('-').Select(t => t.Split(':'))
        .Select(t => int.Parse(t[0], CultureInfo.InvariantCulture) * 60 + double.Parse(t[1], CultureInfo.InvariantCulture)).ToArray()).Select(x => (x[0], x[1])).ToList();
}
