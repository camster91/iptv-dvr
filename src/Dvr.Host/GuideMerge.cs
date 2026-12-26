namespace Dvr.Host;

internal sealed record MergedGuide(CatalogImporter.GuideItem[] Items, IReadOnlyDictionary<string, int> Filled, int Fixed);

// Puts several guides for the same stations together. The main guide is the base: another guide only fills
// hours the main one leaves empty, and only moves a show when two others agree that the main one is wrong.
internal static class GuideMerge
{
    private const long Minute = 60_000, Same = 2 * Minute, Wrong = 5 * Minute, Farthest = 90 * Minute;

    // Every guide already uses the main guide's station names. Guides are named so the owner can see who helped.
    internal static MergedGuide Combine(IReadOnlyList<CatalogImporter.GuideItem> main, IReadOnlyList<(string Id, IReadOnlyList<CatalogImporter.GuideItem> Items)> others, long now, CancellationToken ct = default)
    {
        var filled = others.ToDictionary(o => o.Id, _ => 0, StringComparer.Ordinal);
        if (others.Count == 0) return new(main.ToArray(), filled, 0);
        var stations = main.ToLookup(x => x.Channel, StringComparer.Ordinal);
        var extra = others.Select(o => (o.Id, Items: o.Items.Where(x => x.End.ToUnixTimeMilliseconds() > now).ToLookup(x => x.Channel, StringComparer.Ordinal))).ToArray();
        var result = new List<CatalogImporter.GuideItem>(main.Count); var corrected = 0;
        foreach (var station in stations.Select(g => g.Key).Concat(extra.SelectMany(e => e.Items.Select(g => g.Key))).Distinct(StringComparer.Ordinal).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var shows = stations[station].OrderBy(x => x.Start).ToArray();
            corrected += FixTimes(shows, extra.Select(e => e.Items[station].OrderBy(x => x.Start).ToArray()).Where(x => x.Length > 0).ToArray(), now);
            var taken = shows.Select(x => (Start: Ms(x.Start), End: Ms(x.End))).OrderBy(x => x.Start).ToList();
            result.AddRange(shows);
            foreach (var guide in extra)
                foreach (var show in guide.Items[station].OrderBy(x => x.Start))
                {
                    var (start, end) = (Ms(show.Start), Ms(show.End));
                    var at = taken.FindIndex(x => x.End > start);
                    if (at >= 0 && taken[at].Start < end) continue;
                    taken.Insert(at < 0 ? taken.Count : at, (start, end));
                    result.Add(show);
                    filled[guide.Id]++;
                }
        }
        return new(result.ToArray(), filled, corrected);
    }

    // Changes shows in place. Returns how many times were corrected.
    private static int FixTimes(CatalogImporter.GuideItem[] shows, CatalogImporter.GuideItem[][] others, long now)
    {
        if (others.Length < 2) return 0;
        var titles = others.Select(o => o.ToLookup(x => FindFold.Normalize(x.Title), StringComparer.Ordinal)).ToArray();
        var before = (CatalogImporter.GuideItem[])shows.Clone();
        var moved = new HashSet<int>();
        for (var i = 0; i < shows.Length; i++)
        {
            var start = Ms(shows[i].Start);
            if (Ms(shows[i].End) <= now || start <= now) continue;
            var title = FindFold.Normalize(shows[i].Title);
            var found = titles.Select(t => t[title].MinBy(x => Math.Abs(Ms(x.Start) - start))).Where(x => x is not null).Select(x => x!).ToArray();
            // Anyone who agrees with the main guide settles it.
            if (found.Length < 2 || found.Any(x => Math.Abs(Ms(x.Start) - start) < Wrong)) continue;
            var agreed = found.FirstOrDefault(x => found.Count(y => Math.Abs(Ms(y.Start) - Ms(x.Start)) <= Same) >= 2);
            if (agreed is null || Math.Abs(Ms(agreed.Start) - start) > Farthest) continue;
            shows[i] = shows[i] with { Start = agreed.Start, End = agreed.End };
            moved.Add(i);
        }
        // A corrected show that lands on top of another one was not a correction. Undo until everything fits.
        while (moved.Count > 0)
        {
            var clash = moved.Where(i => Enumerable.Range(0, shows.Length).Any(j => j != i && shows[j].Start < shows[i].End && shows[j].End > shows[i].Start)).ToArray();
            if (clash.Length == 0) break;
            foreach (var i in clash) { shows[i] = before[i]; moved.Remove(i); }
        }
        return moved.Count;
    }

    private static long Ms(DateTimeOffset at) => at.ToUnixTimeMilliseconds();
}
