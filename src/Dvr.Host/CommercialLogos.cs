using System.Globalization;

namespace Dvr.Host;

// Seconds in which Comskip saw the channel logo, read from its per-frame report.
internal sealed class LogoTrack(double[] share)
{
    internal const double Reliable = 0.5;

    internal static LogoTrack? Read(string path)
    {
        if (!File.Exists(path)) return null;
        var seen = new List<(int Logo, int Frames)>();
        foreach (var line in File.ReadLines(path))
        {
            // frame,brightness,scene_change,logo,...,PTS(17th)
            var fields = line.Split(',');
            if (fields.Length < 17 || !double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var logo)
                || !double.TryParse(fields[16], NumberStyles.Float, CultureInfo.InvariantCulture, out var at) || at is < 0 or > 86_400) continue;
            while (seen.Count <= (int)at) seen.Add(default);
            var (count, frames) = seen[(int)at];
            seen[(int)at] = (count + (logo > 0 ? 1 : 0), frames + 1);
        }
        return seen.Count < 60 ? null : new(seen.Select(x => x.Frames == 0 ? double.NaN : (double)x.Logo / x.Frames).ToArray());
    }

    internal double Share(double start, double end)
    {
        double sum = 0; var count = 0;
        for (var i = Math.Max(0, (int)Math.Ceiling(start)); i < Math.Min(share.Length, (int)end); i++)
            if (!double.IsNaN(share[i])) { sum += share[i]; count++; }
        return count == 0 ? 1 : sum / count;
    }

    // 1 = the logo is always there in the show and never in the breaks; 0 = it says nothing.
    internal double Reliability(IReadOnlyList<(double Start, double End)> keep) => Averages(keep) is var (kept, cut) ? kept - cut : 0;

    // Missed breaks and a neighbouring programme lower the kept share, so that bar is low.
    // A logo that shows up inside known breaks is not a show logo.
    internal bool MarksShow(IReadOnlyList<(double Start, double End)> keep) => Averages(keep) is var (kept, cut) && kept >= 0.3 && cut <= 0.1;

    private (double Kept, double Cut)? Averages(IReadOnlyList<(double Start, double End)> keep)
    {
        var breaks = CommercialLearning.Remove([(0, share.Length)], keep);
        if (CommercialLearning.Length(breaks) < 60) return null;
        return (Average(keep), Average(breaks));

        double Average(IReadOnlyList<(double Start, double End)> ranges)
        {
            var length = CommercialLearning.Length(ranges);
            return length <= 0 ? 0 : ranges.Sum(range => Share(range.Start, range.End) * (range.End - range.Start)) / length;
        }
    }
}

// Best logo found so far for each channel and picture size, so a recording does not have to find it again.
internal static class ChannelLogos
{
    // Every so often look afresh, so a better or changed logo can replace the saved one.
    private const int RefreshEvery = 5;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS commercial_logos(logo_key TEXT PRIMARY KEY,logo TEXT NOT NULL,reliability REAL NOT NULL,
          uses INTEGER NOT NULL DEFAULT 0,updated_ms INTEGER NOT NULL)
        """);

    internal static string? Take(DvrStore store, string key)
    {
        var row = store.Db.Query("SELECT logo,uses FROM commercial_logos WHERE logo_key=?", key).SingleOrDefault();
        if (row is null) return null;
        store.Db.Execute("UPDATE commercial_logos SET uses=uses+1 WHERE logo_key=?", key);
        return ((long)row["uses"]! + 1) % RefreshEvery == 0 ? null : (string)row["logo"]!;
    }

    internal static void Learn(DvrStore store, string key, string? found, double reliability, bool usedSaved, long nowMs)
    {
        if (usedSaved)
        {
            // The channel changed its logo: forget it and find the new one next time.
            if (reliability < 0.2) Forget(store, key);
            else store.Db.Execute("UPDATE commercial_logos SET reliability=(reliability+?)/2.0,updated_ms=? WHERE logo_key=?",
                reliability.ToString("R", CultureInfo.InvariantCulture), nowMs, key);
            return;
        }
        if (string.IsNullOrWhiteSpace(found) || found.Length > 1_000_000 || reliability < LogoTrack.Reliable) return;
        store.Db.Execute("""
            INSERT INTO commercial_logos(logo_key,logo,reliability,updated_ms) VALUES(?,?,?,?)
            ON CONFLICT(logo_key) DO UPDATE SET logo=excluded.logo,reliability=excluded.reliability,updated_ms=excluded.updated_ms
            WHERE excluded.reliability>=commercial_logos.reliability
            """, key, found, reliability, nowMs);
    }

    internal static void Forget(DvrStore store, string key) => store.Db.Execute("DELETE FROM commercial_logos WHERE logo_key=?", key);
}
