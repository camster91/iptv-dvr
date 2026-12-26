namespace Dvr.Host;

// Some stations run minutes ahead of or behind their guide, every day. The ad finder already knows where the
// breaks fell in past recordings. When the same shift lines up with the listed start and end of several shows,
// that is the station's own clock, and later bookings on it start earlier or end later to match.
// Bookings only ever get longer, so a wrong guess costs minutes of disk and never part of a show.
internal static class ShowClock
{
    internal const int Smallest = 60, Largest = 900, Tolerance = 20, Evidence = 8;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS station_clocks(source_id TEXT NOT NULL,guide_key TEXT NOT NULL,offset_seconds INTEGER NOT NULL,
          recordings INTEGER NOT NULL,updated_ms INTEGER NOT NULL,PRIMARY KEY(source_id,guide_key)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS clock_bookings(job_id TEXT PRIMARY KEY,seconds INTEGER NOT NULL,at_ms INTEGER NOT NULL);
        """);

    // One past recording. Start and End are where the guide put the show, in seconds from the start of the file.
    internal sealed record Sample(string Title, double Duration, double Start, double End, IReadOnlyList<(double Start, double End)> Keep);

    // Seconds the station runs late (positive) or early (negative); null when there is no steady shift.
    internal static int? Offset(IReadOnlyList<Sample> samples)
    {
        var seen = samples.Select(s => (Sample: s,
            Starts: s.Keep.Select(k => k.Start).Where(at => Inside(s, at)).Select(at => at - s.Start).Where(d => Math.Abs(d) <= Largest).ToArray(),
            Ends: s.Keep.Select(k => k.End).Where(at => Inside(s, at)).Select(at => at - s.End).Where(d => Math.Abs(d) <= Largest).ToArray())).ToArray();
        (int Score, double Middle) Judge(double shift)
        {
            int score = 0, looked = 0, agreed = 0;
            var titles = new HashSet<string>(StringComparer.Ordinal);
            var hits = new List<double>();
            foreach (var (sample, starts, ends) in seen)
            {
                bool canStart = Inside(sample, sample.Start + shift), canEnd = Inside(sample, sample.End + shift);
                if (!canStart && !canEnd) continue;
                looked++;
                var start = starts.Where(d => Math.Abs(d - shift) <= Tolerance).ToArray();
                var end = ends.Where(d => Math.Abs(d - shift) <= Tolerance).ToArray();
                // Both edges have to agree when both can be seen. A break at the same minute of every episode moves only one.
                if (canStart && start.Length == 0 || canEnd && end.Length == 0) continue;
                agreed++;
                score += canStart && canEnd ? 2 : 1;
                titles.Add(sample.Title);
                hits.AddRange(start); hits.AddRange(end);
            }
            if (score < Evidence || titles.Count < 2 || agreed * 4 < looked * 3) return (0, 0);
            hits.Sort();
            return (score, hits[hits.Count / 2]);
        }
        var best = seen.SelectMany(s => s.Starts.Concat(s.Ends)).Select(d => Math.Round(d)).Distinct().Select(Judge)
            .OrderByDescending(x => x.Score).ThenBy(x => Math.Abs(x.Middle)).FirstOrDefault();
        return best.Score == 0 || Math.Abs(best.Middle) < Smallest ? null : (int)Math.Round(best.Middle);
    }

    // The first and last moments are where the recording was cut, not where a show began.
    private static bool Inside(Sample s, double at) => at > 30 && at < s.Duration - 30;

    internal static void Learn(DvrStore store, long now)
    {
        var samples = store.Db.Query("""
            SELECT c.source_id,c.guide_key,h.title_fold,h.duration,h.keep_ranges,e.started_ms,p.start_ms,p.end_ms
            FROM commercial_history h JOIN recordings r ON r.id=h.recording_id JOIN jobs j ON j.id=r.job_id
            JOIN programmes p ON p.id=j.programme_id JOIN channels c ON c.id=j.channel_id
            JOIN recording_epochs e ON e.recording_id=r.id
            WHERE h.kept>=h.floor AND h.learned_ms>=? AND c.guide_key IS NOT NULL AND r.status='complete'
              AND NOT EXISTS(SELECT 1 FROM recording_epochs o WHERE o.recording_id=r.id AND o.epoch<>e.epoch)
              AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=r.id AND v.reason<>'reviewed-ok')
            ORDER BY h.learned_ms DESC
            """, now - 45L * 86_400_000);
        store.Db.Transaction(() =>
        {
            store.Db.Execute("DELETE FROM station_clocks");
            foreach (var station in samples.GroupBy(r => ((string)r["source_id"]!, (string)r["guide_key"]!)))
            {
                // Only the latest dozen: stations and guides get corrected.
                var recent = station.Take(12).Select(r => new Sample((string)r["title_fold"]!, Convert.ToDouble(r["duration"]),
                    ((long)r["start_ms"]! - (long)r["started_ms"]!) / 1000d, ((long)r["end_ms"]! - (long)r["started_ms"]!) / 1000d,
                    CommercialHistory.Ranges((string)r["keep_ranges"]!))).ToArray();
                if (Offset(recent) is { } offset)
                    store.Db.Execute("INSERT INTO station_clocks(source_id,guide_key,offset_seconds,recordings,updated_ms) VALUES(?,?,?,?,?)",
                        station.Key.Item1, station.Key.Item2, offset, recent.Length, now);
            }
            return 0;
        });
    }

    // Lengthens waiting bookings once each. One that would crowd out another show is left as it was.
    internal static int Apply(DvrStore store, long now) => !Helpers.On(store, Helpers.Clock) ? 0 : store.Db.Transaction(() =>
    {
        var changed = 0;
        foreach (var job in store.Db.Query("""
            SELECT j.id,j.title,j.start_ms,j.end_ms,k.offset_seconds FROM jobs j JOIN channels c ON c.id=j.channel_id
            JOIN station_clocks k ON k.source_id=c.source_id AND k.guide_key=c.guide_key
            WHERE j.state='scheduled' AND j.programme_id IS NOT NULL AND j.start_ms>?
              AND NOT EXISTS(SELECT 1 FROM clock_bookings b WHERE b.job_id=j.id)
            ORDER BY j.start_ms,j.id
            """, now + 1_200_000))
        {
            var shift = (long)job["offset_seconds"]! * 1000;
            long start = (long)job["start_ms"]!, end = (long)job["end_ms"]!;
            // Only the added minutes are new, so only they can clash.
            if (BookingLimits.Conflict(store.Db, (string)job["title"]!, shift < 0 ? start + shift : end, shift < 0 ? start : end + shift) is not null) continue;
            store.Db.Execute("UPDATE jobs SET start_ms=?,end_ms=?,version=version+1 WHERE id=? AND state='scheduled'",
                start + Math.Min(0, shift), end + Math.Max(0, shift), job["id"]);
            store.Db.Execute("INSERT INTO clock_bookings(job_id,seconds,at_ms) VALUES(?,?,?)", job["id"], job["offset_seconds"], now);
            changed++;
        }
        store.Db.Execute("DELETE FROM clock_bookings WHERE at_ms<?", now - 90L * 86_400_000);
        return changed;
    });

    internal static object Report(DvrStore store) => new
    {
        stations = store.Db.Query("""
            SELECT k.offset_seconds,k.recordings,(SELECT MIN(c.name) FROM channels c WHERE c.source_id=k.source_id AND c.guide_key=k.guide_key AND c.catalog_state='active') AS name
            FROM station_clocks k ORDER BY name
            """).Select(r => new { name = r["name"] as string ?? "Unknown station", offsetSeconds = r["offset_seconds"], recordings = r["recordings"] })
    };
}
