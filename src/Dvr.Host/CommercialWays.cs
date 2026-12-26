using System.Globalization;

namespace Dvr.Host;

// Comskip can decide again from the report of its first look, in about a second. So every recording is judged in a few
// ways, and each channel keeps score of which one finds its breaks best.
internal static class CommercialWays
{
    // Extra signs Comskip may use: 64 = silence, 4 = scene changes.
    internal sealed record Way(string Name, int Signs);

    internal const string Usual = "usual";
    // Silence is what tells adverts apart on channels that don't go black between them, so that is where a channel starts.
    internal static readonly Way[] Extra = [new("silence-and-scenes", 64 | 4), new("silence", 64)];
    private const int Needed = 3;
    // Seconds per recording. A smaller difference isn't worth switching for.
    private const double Margin = 10;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS commercial_ways(channel TEXT NOT NULL,way TEXT NOT NULL,recordings INTEGER NOT NULL,missed REAL NOT NULL,lost REAL NOT NULL,updated_ms INTEGER NOT NULL,PRIMARY KEY(channel,way));
        """);

    // The same settings with more signs switched on. 43 is what Comskip comes with.
    internal static IEnumerable<string> Settings(IEnumerable<string> ini, Way way)
    {
        var lines = ini.ToArray();
        static bool Method(string line) => line.Split('=', 2)[0].Trim().Equals("detect_method", StringComparison.OrdinalIgnoreCase);
        var method = lines.Where(Method).Select(line => int.TryParse(line.Split('=', 2)[^1].Split(';')[0].Trim(), out var value) ? value : 0).LastOrDefault(x => x > 0);
        return lines.Where(line => !Method(line) && !line.TrimStart().StartsWith("output_framearray", StringComparison.OrdinalIgnoreCase))
            .Append("detect_method=" + ((method == 0 ? 43 : method) | way.Signs).ToString(CultureInfo.InvariantCulture)).Append("output_framearray=0");
    }

    // Looking harder may find more between the first and the last part of the show, but a quiet opening scene before the
    // titles looks like an advert too. So how much goes off the ends is left to the usual way.
    internal static List<(double Start, double End)> KeepEnds(IReadOnlyList<(double Start, double End)> found, IReadOnlyList<(double Start, double End)> usual)
    {
        var result = found.ToList();
        if (result.Count == 0 || usual.Count == 0) return usual.ToList();
        result[0] = (Math.Min(result[0].Start, usual[0].Start), result[0].End);
        result[^1] = (result[^1].Start, Math.Max(result[^1].End, usual[^1].End));
        return result;
    }

    // Best first. A channel changes only after three recordings, and only for a clear difference.
    internal static IReadOnlyList<string> Order(DvrStore store, string channel)
    {
        var cost = store.Db.Query("SELECT way,recordings,missed,lost FROM commercial_ways WHERE channel=? AND recordings>=?", channel, Needed)
            // Losing a piece of the show is worse than an advert that stays in.
            .ToDictionary(x => (string)x["way"]!, x => (Convert.ToDouble(x["missed"], CultureInfo.InvariantCulture) + 2 * Convert.ToDouble(x["lost"], CultureInfo.InvariantCulture)) / Convert.ToInt64(x["recordings"]));
        string[] order = [.. Extra.Select(x => x.Name), Usual];
        if (!cost.TryGetValue(order[0], out var first)) return order;
        var best = order.Where(cost.ContainsKey).MinBy(x => cost[x])!;
        return cost[best] + Margin > first ? order : [best, .. order.Where(x => x != best)];
    }

    // Scores every way against a cut that is trusted: known adverts it left in, and show it would have taken.
    internal static void Learn(DvrStore store, string channel, IReadOnlyDictionary<string, List<(double Start, double End)>> found, IReadOnlyList<(double Start, double End)> trusted,
        IReadOnlyList<(double Start, double End)> adverts, double duration, long now)
    {
        // Without a minute of known adverts there is nothing to measure against.
        if (CommercialLearning.Length(adverts) < 60) return;
        store.Db.Transaction(() =>
        {
            foreach (var (way, keep) in found)
            {
                var missed = CommercialLearning.Length(adverts) - CommercialLearning.Length(CommercialLearning.Remove(adverts, keep));
                var lost = CommercialLearning.Length(CommercialLearning.Remove(CommercialLearning.Remove(trusted, keep), adverts));
                store.Db.Execute("""
                    INSERT INTO commercial_ways(channel,way,recordings,missed,lost,updated_ms) VALUES(?,?,1,?,?,?)
                    ON CONFLICT(channel,way) DO UPDATE SET recordings=recordings+1,missed=missed+excluded.missed,lost=lost+excluded.lost,updated_ms=excluded.updated_ms
                    """, channel, way, Math.Round(missed, 1), Math.Round(lost, 1), now);
            }
            // Recent recordings count most: a channel can change how it goes to adverts.
            store.Db.Execute("UPDATE commercial_ways SET recordings=recordings/2,missed=missed/2,lost=lost/2 WHERE channel=? AND recordings>=20", channel);
            return 0;
        });
    }
}
