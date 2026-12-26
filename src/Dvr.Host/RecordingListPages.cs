using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Dvr.Host;

internal static class RecordingListPages
{
    private const int PageSize = 50;
    private const int MaximumPageSize = 100;
    private const string ActiveJobs = "state IN ('recording','finalizing','scheduled')";
    private const string JobRank = "CASE state WHEN 'recording' THEN 0 WHEN 'finalizing' THEN 1 WHEN 'scheduled' THEN 2 ELSE 3 END";
    private const string JobTime = "CASE WHEN " + ActiveJobs + " THEN start_ms ELSE -start_ms END";
    private const string RecordingTime = "COALESCE(-COALESCE(finished_ms,started_ms),9223372036854775807)";
    private const string PlayableRecording = "r.has_media=1 AND r.status IN ('complete','partial','growing') AND r.deletion_state='none'";
    // Every booking has a recording from the start. Until there is something to show for it, it belongs under Scheduled.
    private const string NotJustBooked = "(r.has_media=1 OR NOT EXISTS (SELECT 1 FROM jobs b WHERE b.id=r.job_id AND b.state IN ('scheduled','cancelled','conflict')))";
    private const string SearchRecordings = """
        AND (r.title LIKE ? ESCAPE '\' OR EXISTS (
            SELECT 1 FROM jobs j
            LEFT JOIN channels ch ON ch.id=j.channel_id
            LEFT JOIN programmes p ON p.id=j.programme_id
            LEFT JOIN guide_airings a ON a.id=p.airing_id
            WHERE j.id=r.job_id AND (a.subtitle LIKE ? ESCAPE '\' OR ch.name LIKE ? ESCAPE '\')
        ))
        """;

    internal static void CreateIndexes(NativeSqlite db) => db.Execute($"""
        CREATE INDEX IF NOT EXISTS jobs_list_order ON jobs(({JobRank}),({JobTime}),id);
        CREATE INDEX IF NOT EXISTS jobs_active_list_order ON jobs(({JobRank}),({JobTime}),id) WHERE {ActiveJobs};
        CREATE INDEX IF NOT EXISTS recordings_list_order ON recordings(({RecordingTime}),id);
        """);

    internal static IResult Jobs(NativeSqlite db, string? view, string? cursor, int? limit)
    {
        var activeOnly = view == "active";
        if (view is not (null or "active") || !TryReadPage(activeOnly ? "active" : "jobs", cursor, limit, 3, out var page))
            return BadPage();

        var activeFilter = activeOnly ? $"AND {ActiveJobs}" : "";
        var rows = db.Query($"""
            WITH page AS (
                SELECT id,{JobRank} AS page_rank,{JobTime} AS page_time FROM jobs
                WHERE ({JobRank},{JobTime},id) > (?,?,?) {activeFilter}
                ORDER BY page_rank,page_time,id LIMIT ?
            )
            SELECT j.*, ch.name AS channel_name, a.subtitle AS episode_subtitle, p.start_ms AS show_start_ms, p.end_ms AS show_end_ms,
                COALESCE(r.has_media=1 AND r.status IN ('complete','partial','growing')
                    AND r.deletion_state='none',0) AS recording_available, page.page_rank, page.page_time
            FROM page JOIN jobs j ON j.id=page.id
            LEFT JOIN recordings r ON r.id=j.recording_id
            LEFT JOIN channels ch ON ch.id=j.channel_id
            LEFT JOIN programmes p ON p.id=j.programme_id
            LEFT JOIN guide_airings a ON a.id=p.airing_id
            ORDER BY page.page_rank,page.page_time,page.id
            """, page.Rank, page.Time, page.Id, page.Limit + 1);
        return Result(rows, page);
    }

    internal static IResult Recordings(NativeSqlite db, string? filter, string? cursor, int? limit, string? search, string? plexLiveRecording)
    {
        var scope = filter ?? "all";
        var condition = scope switch
        {
            "all" => "",
            "playable" => "AND " + PlayableRecording,
            "partial" => "AND r.status='partial'",
            "failed" => "AND r.status='failed'",
            "kept" => "AND r.keep_flag=1",
            "commercials-removed" => "AND " + PlayableRecording +
                " AND EXISTS (SELECT 1 FROM commercial_exports e WHERE e.recording_id=r.id AND e.state='published' AND e.marked=0)",
            _ => null
        };
        if (search is { Length: > 120 } || search?.Any(char.IsControl) == true) return BadPage();
        search = search?.Trim();
        var searching = !string.IsNullOrEmpty(search);
        if (searching)
            scope += "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(search!)).AsSpan(0, 8));
        if (condition is null || !TryReadPage(scope, cursor, limit, 0, out var page)) return BadPage();
        var args = new List<object?> { page.Time, page.Id };
        if (searching)
        {
            var pattern = "%" + search!.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";
            args.AddRange([pattern, pattern, pattern]);
        }
        args.Add(page.Limit + 1);
        args.Add(plexLiveRecording);
        // The delivery table only exists once Plex deliveries have been switched on.
        var plexState = db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='plex_exports')") == 0
            ? "NULL" : "(SELECT x.state FROM plex_exports x WHERE x.recording_id=r.id)";

        var rows = db.Query($"""
            WITH page AS (
                SELECT r.id,{RecordingTime} AS page_time FROM recordings r
                WHERE r.deletion_state<>'deleted' AND {NotJustBooked} AND ({RecordingTime},r.id) > (?,?) {condition} {(searching ? SearchRecordings : "")}
                ORDER BY page_time,id LIMIT ?
            )
            SELECT r.*, r.id IS ? AS plex_live_available, ch.name AS channel_name, a.subtitle AS episode_subtitle, j.reason, CASE WHEN e.state='published' AND e.marked=1 THEN 'marked' ELSE e.state END AS commercial_state, e.doubt AS commercial_doubt, {plexState} AS plex_state,
                (SELECT reason FROM recording_content_reviews v WHERE v.recording_id=r.id) AS content_review,
                EXISTS (SELECT 1 FROM gaps g WHERE g.recording_id=r.id AND g.cause='storage-limit-reached') AS storage_limited,
                (SELECT SUM(s.duration_seconds) FROM recording_segments s WHERE s.recording_id=r.id) AS captured_seconds,
                EXISTS (SELECT 1 FROM recording_epochs e WHERE e.recording_id=r.id AND e.reason='feed-fallback') AS feed_fallback_used,
                EXISTS (SELECT 1 FROM recording_segments s WHERE s.recording_id=r.id AND s.epoch >=
                    (SELECT MIN(e.epoch) FROM recording_epochs e WHERE e.recording_id=r.id AND e.reason='feed-fallback')) AS feed_fallback_saved,
                0 AS page_rank, page.page_time
            FROM page JOIN recordings r ON r.id=page.id
            LEFT JOIN commercial_exports e ON e.recording_id=r.id
            LEFT JOIN jobs j ON j.id=r.job_id
            LEFT JOIN channels ch ON ch.id=j.channel_id
            LEFT JOIN programmes p ON p.id=j.programme_id
            LEFT JOIN guide_airings a ON a.id=p.airing_id
            ORDER BY page.page_time,page.id
            """, args.ToArray());
        return Result(rows, page);
    }

    private static IResult Result(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, Page page)
    {
        string? nextCursor = null;
        if (rows.Count > page.Limit)
        {
            var last = rows[page.Limit - 1];
            nextCursor = FormattableString.Invariant($"{page.Scope}.{last["page_rank"]}.{last["page_time"]}.{last["id"]}");
        }
        var items = rows.Take(page.Limit).Select(row => row.Where(field => field.Key is not ("page_rank" or "page_time"))
            .ToDictionary(field => field.Key, field => field.Value));
        return Results.Ok(new { items, nextCursor });
    }

    private static bool TryReadPage(string scope, string? cursor, int? limit, int maximumRank, out Page page)
    {
        var size = limit ?? PageSize;
        page = new Page(scope, size, -1, long.MinValue, "");
        if (size is < 1 or > MaximumPageSize) return false;
        if (cursor is null) return true;
        if (cursor.Length is < 1 or > 192) return false;
        var parts = cursor.Split('.');
        if (parts.Length != 4 || parts[0] != scope ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rank) ||
            rank < 0 || rank > maximumRank ||
            !long.TryParse(parts[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var time) ||
            parts[3].Length is < 1 or > 128 || parts[3].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return false;
        page = new Page(scope, size, rank, time, parts[3]);
        return true;
    }

    private static IResult BadPage() => Results.BadRequest(new { code = "recording-list-query-invalid" });
    private sealed record Page(string Scope, int Limit, int Rank, long Time, string Id);
}
