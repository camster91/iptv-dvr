namespace Dvr.Host;

// Read-only view: each guide station with its feed copies, ranked the same way the
// recorder ranks them (pinned first, unreliable and often dropping ones last, then the best picture and the 30-day record), plus recent history.
internal static class StationHealthService
{
    internal static object List(DvrStore store, string search)
    {
        if (search.Length > 120) throw new FindException(422, "station-search-invalid");
        var now = DateTimeOffset.UtcNow;
        var term = FindFold.Normalize(search);
        var rows = store.Db.Query("""
            WITH station AS (
                SELECT c.id,c.name,c.enabled,c.version,g.id AS guide_id,COALESCE(anchor.name,g.guide_key) AS station_name,
                  s.name AS source_name,(c.id IS pref.channel_id) AS pinned,COALESCE(pref.version,0) AS preference_version,
                  t.outcome AS retest_outcome,t.tested_ms AS retest_ms
                FROM source_guides g JOIN sources s ON s.id=g.source_id AND s.enabled=1 AND g.generation=s.catalog_generation
                JOIN guide_eligible_channels c ON c.source_id=s.id AND c.guide_key=g.guide_key
                  AND c.catalog_state='active' AND c.last_seen_generation=s.catalog_generation AND c.guide_override_state<>'cleared'
                LEFT JOIN guide_eligible_channels anchor ON anchor.id=g.anchor_channel_id
                LEFT JOIN guide_feed_preferences pref ON pref.guide_id=g.id
                LEFT JOIN feed_retests t ON t.channel_id=c.id
                WHERE (?='' OR INSTR(dvr_fold(COALESCE(anchor.name,g.guide_key)),?)>0)
                  AND (?<>'' OR EXISTS(SELECT 1 FROM feed_capture_samples x JOIN guide_eligible_channels m ON m.id=x.channel_id
                    WHERE m.source_id=s.id AND m.guide_key=g.guide_key))
            )
            """ + FeedCaptureHistory.History + """

            SELECT c.*,COALESCE(h.samples,0) AS samples,COALESCE(h.errors,0) AS errors,COALESCE(h.seconds,0.0) AS seconds,
              h.last_ms,COALESCE(h.score,0.5) AS score,q.width,q.height,q.outcome,q.code,q.tested_ms
            FROM station c LEFT JOIN history h ON h.channel_id=c.id
            """ + FeedQuality.Join + " ORDER BY c.station_name COLLATE NOCASE,c.guide_id,c.pinned DESC," + FeedCaptureHistory.Best + """
            ,c.id
            LIMIT 600
            """, term, term, term, now.AddDays(-7).ToUnixTimeMilliseconds(), now.AddDays(-30).ToUnixTimeMilliseconds());
        var stations = rows.GroupBy(r => (string)r["guide_id"]!).Select(g => new
        {
            guideId = g.Key,
            name = (string)g.First()["station_name"]!,
            source = g.First()["source_name"] as string,
            preferenceVersion = (long)g.First()["preference_version"]!,
            feeds = g.Select((r, i) => new
            {
                id = (string)r["id"]!, name = (string)r["name"]!, source = r["source_name"] as string,
                rank = i + 1, pinned = (long)r["pinned"]! == 1, enabled = (long)r["enabled"]! == 1,
                version = (long)r["version"]!, recordings = (long)r["samples"]!, drops = (long)r["errors"]!,
                hours = Math.Round(Convert.ToDouble(r["seconds"]) / 3600, 1), lastUsedMs = r["last_ms"],
                score = Math.Round(Convert.ToDouble(r["score"]) * 100),
                quality = FeedQuality.Label(r["height"] as long?), width = r["width"], height = r["height"],
                test = r["outcome"] as string, testProblem = r["outcome"] is "bad" ? r["code"] as string : null, testedMs = r["tested_ms"],
                retest = r["retest_outcome"] as string, retestedMs = r["retest_ms"]
            }).ToArray()
        }).Take(150).ToArray();
        // The same station from different providers is shown together. The recorder still
        // only switches between copies of one provider's station; the grouping is for reading.
        var groups = stations.GroupBy(s => GroupKey(s.name)).Select(g => new
        {
            key = g.Key, name = g.First().name, providers = g.Select(s => s.source).Distinct().Count(), stations = g.ToArray()
        }).ToArray();
        return new { items = stations, groups };
    }

    private static readonly System.Text.RegularExpressions.Regex Parenthesised = new(@"\([^)]*\)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex CountryPrefix = new(@"^\s*(?:USA?|CA|CAN|UK)\s*[:|\-]\s*", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Quality = new(@"(?:\s+(?:UHD|FHD|HD|SD|4K|720P|1080P|2160P|HEVC|H265|EAST|WEST))+\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // "US: ESPN HD (A)" and "ESPN" share a key; different stations keep different keys.
    internal static string GroupKey(string name)
    {
        var value = CountryPrefix.Replace(Parenthesised.Replace(name, " "), "");
        value = string.Join(' ', value.Replace(".", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        value = Quality.Replace(value, "");
        var folded = FindFold.Normalize(value);
        return folded.Length > 0 ? folded : FindFold.Normalize(name);
    }

    internal static object History(DvrStore store, string channelId) => new
    {
        items = store.Db.Query("""
            SELECT h.recording_id,h.observed_ms,h.playable_seconds,h.source_error,r.title
            FROM feed_capture_samples h LEFT JOIN recordings r ON r.id=h.recording_id
            WHERE h.channel_id=? ORDER BY h.observed_ms DESC LIMIT 10
            """, channelId)
    };
}
