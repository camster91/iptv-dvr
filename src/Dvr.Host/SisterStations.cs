using System.Text.RegularExpressions;

namespace Dvr.Host;

// Channels that show the same programme a few hours apart: "AMC East" and "AMC West", or "ITV" and "ITV +1".
// They are a second chance for shows whose guide doesn't say which episode it is.
internal static partial class SisterStations
{
    private const long Hour = 3_600_000, Off = 5 * 60_000;

    [GeneratedRegex(@"\b(east|west|pacific|mountain)(?:\s+(?:coast|feed|time))?\b|\+\s?([1-9])\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Shift();

    // How many hours after `station` the `other` one shows the same thing; null when they aren't sisters.
    // The exact number matters: a court show can have two new cases back to back.
    internal static int? HoursLater(string station, string other)
    {
        var (network, hours) = Read(station);
        var (same, later) = Read(other);
        return network.Length > 1 && network == same && later > hours ? later - hours : null;
    }

    private static (string Network, int Hours) Read(string name)
    {
        var hours = 0;
        var network = Shift().Replace(name, found =>
        {
            hours = found.Groups[2].Success ? found.Groups[2].Value[0] - '0' : found.Groups[1].Value.ToLowerInvariant() switch { "east" => 0, "mountain" => 2, _ => 3 };
            return " ";
        });
        return (GuideMatch.Exact(network), hours);
    }

    // The same show on a sister station, later the same day. Soonest first.
    internal static IReadOnlyList<string> Later(DvrStore store, string airingId, long after)
    {
        var show = store.Db.Query("""
            SELECT a.title,a.subtitle,a.start_ms,a.end_ms,(SELECT c.name FROM channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key AND c.catalog_state='active' ORDER BY c.id LIMIT 1) AS station
            FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE a.id=?
            """, airingId).SingleOrDefault();
        if (show?["station"] is not string station) return [];
        long start = (long)show["start_ms"]!, end = (long)show["end_ms"]!;
        return store.Db.Query("""
            SELECT a.id,a.subtitle,a.start_ms,(SELECT c.name FROM channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key AND c.catalog_state='active' ORDER BY c.id LIMIT 1) AS station
            FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN sources s ON s.id=g.source_id AND s.enabled=1 AND s.catalog_generation=a.generation AND g.generation=a.generation
            WHERE a.title=? AND a.current=1 AND a.start_ms BETWEEN ? AND ? AND a.start_ms>? AND ABS((a.end_ms-a.start_ms)-?)<=?
              AND NOT EXISTS(SELECT 1 FROM jobs j JOIN programmes q ON q.id=j.programme_id WHERE q.airing_id=a.id)
            ORDER BY a.start_ms,a.id LIMIT 200
            """, show["title"], start + Hour - Off, start + 9 * Hour + Off, after, end - start, Off)
            .Where(other => other["station"] is string name && HoursLater(station, name) is { } hours
                && Math.Abs((long)other["start_ms"]! - start - hours * Hour) <= Off
                && (show["subtitle"] is not string { Length: > 0 } mine || other["subtitle"] is not string { Length: > 0 } theirs || FindFold.Normalize(mine) == FindFold.Normalize(theirs)))
            .Select(other => (string)other["id"]!).ToArray();
    }
}
