namespace Dvr.Host;

internal sealed record OtherShowing(string AiringId, string FeedId, string GuideId, string Channel, long StartMs, long EndMs);

// When a show can't be recorded because too much is on at once, finds another showing of the same episode that fits.
internal static class ClashFixer
{
    // Surely the same episode, or the same film. {0} is the listing's table, {1} its episode number.
    internal const string Same = """
        dvr_fold({0}.title)=dvr_fold(?) AND (({0}.identity='verified' AND {0}.episode_key=?) OR ({0}.episode_key IS NULL OR ? IS NULL) AND {1}=?
          OR (?=1 AND {0}.category='movie' AND ABS({0}.end_ms-{0}.start_ms-?)<=1800000))
        """;

    // Soonest first, and of two at the same time the one on the station it was asked for. Empty when the guide
    // doesn't say which episode it is and no sister station has it later: many court shows have no episode numbers, and a guess would record another case.
    internal static IReadOnlyList<OtherShowing> Find(DvrStore store, string airingId, int preSeconds, int postSeconds, long now, int most = 1)
    {
        if (store.Db.Query("""
            SELECT a.title,a.category,a.start_ms,a.end_ms,a.guide_id,CASE WHEN a.identity='verified' THEN a.episode_key END AS episode_key,COALESCE(n.number,a.season_number*1000+a.episode_number) AS number
            FROM guide_airings a LEFT JOIN series_airing_numbers n ON n.airing_id=a.id WHERE a.id=? AND a.current=1
            """, airingId).SingleOrDefault() is not { } row) return [];
        var episode = row["episode_key"] as string;
        var number = row["number"];
        var film = row["category"] is "movie" ? 1 : 0;
        var sisters = episode is null && number is null && film == 0 ? SisterStations.Later(store, airingId, now + 300_000 + preSeconds * 1000L) : null;
        if (sisters is { Count: 0 }) return [];
        object?[] match = [row["title"], episode, episode, number, film, (long)row["end_ms"]! - (long)row["start_ms"]!];
        // Some showing of it is already booked or recorded.
        if (sisters is null && store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs j JOIN programmes q ON q.id=j.programme_id LEFT JOIN series_airing_numbers m ON m.airing_id=q.airing_id LEFT JOIN guide_airings h ON h.id=q.airing_id WHERE j.state IN ('scheduled','recording','finalizing','complete') AND " +
            string.Format(Same, "q", "COALESCE(m.booked_number,h.season_number*1000+h.episode_number)") + ")", match) == 1) return [];
        var found = new List<OtherShowing>();
        foreach (var other in sisters is not null ? sisters.Select(id => store.Db.Query("SELECT id,guide_id,start_ms,end_ms FROM guide_airings WHERE id=?", id).Single()).ToArray() : store.Db.Query("SELECT a.id,a.guide_id,a.start_ms,a.end_ms FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN sources s ON s.id=g.source_id AND s.enabled=1 AND s.catalog_generation=a.generation AND g.generation=a.generation LEFT JOIN series_airing_numbers n ON n.airing_id=a.id WHERE a.current=1 AND a.start_ms>? AND a.id<>? AND " +
            string.Format(Same, "a", "COALESCE(n.number,a.season_number*1000+a.episode_number)") + " AND NOT EXISTS(SELECT 1 FROM jobs j JOIN programmes q ON q.id=j.programme_id WHERE q.airing_id=a.id) ORDER BY a.start_ms,(a.guide_id IS ?) DESC,a.id LIMIT 60",
            [now + 300_000 + preSeconds * 1000L, airingId, .. match, row["guide_id"]]))
        {
            long start = (long)other["start_ms"]!, end = (long)other["end_ms"]!;
            if (ExtraTime.Fit(store.Db, (string)row["title"]!, start - preSeconds * 1000L, end + postSeconds * 1000L, start, end).Refused is not null) continue;
            if (found.Any(x => x.StartMs == start) || FeedCaptureHistory.Primary(store, (string)other["id"]!) is not { } feed) continue;
            found.Add(new((string)other["id"]!, (string)feed["id"]!, (string)other["guide_id"]!, (string)feed["name"]!, start, end));
            if (found.Count >= most) break;
        }
        return found;
    }

    internal static object Report(DvrStore store, string airingId) => new
    {
        items = Find(store, airingId, 0, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 3)
            .Select(x => new { airingId = x.AiringId, feedId = x.FeedId, channel = x.Channel, startUtcMs = x.StartMs, endUtcMs = x.EndMs })
    };
}
