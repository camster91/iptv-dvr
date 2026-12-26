using System.Text.RegularExpressions;

namespace Dvr.Host;

// The one rule for how many shows may be booked over each other: up to the DVR's recording
// limit in total, and when the owner wants that, a lower limit for court shows. Every way of booking goes through here.
internal static partial class BookingLimits
{
    // Court shows run back to back all day and can fill every stream. No limit of their own unless one is set.
    internal static int CourtShows { get; private set; } = int.MaxValue;
    internal static void Configure(IConfiguration config) => CourtShows = config.GetValue<int?>("Dvr:MaxCourtShows") is > 0 and var most ? most : int.MaxValue;
    internal const string TooMany = "one-ingest-conflict";
    internal const string TooManyCourt = "court-overlap-limit";
    internal const string AlreadyBooked = "airing-already-booked";

    // Null when the show fits as it is; otherwise the reason it doesn't. ExtraTime.Fit also tries it with less extra time.
    internal static string? Conflict(NativeSqlite db, string title, long startMs, long endMs, string? except = null)
    {
        var jobs = db.Query("SELECT title,start_ms,end_ms FROM jobs WHERE state IN ('scheduled','recording') AND start_ms<? AND end_ms>? AND id IS NOT ?", endMs, startMs, except)
            .Select(r => ((string)r["title"]!, (long)r["start_ms"]!, (long)r["end_ms"]!));
        return Refused(title, startMs, jobs);
    }

    // others: the bookings that overlap the show. Counts what records at the same moment, so a long show beside several
    // short ones in a row only counts as two.
    internal static string? Refused(string title, long startMs, IEnumerable<(string Title, long Start, long End)> others)
    {
        var jobs = others.ToArray();
        if (Peak(jobs.Select(j => (j.Start, j.End)), startMs) >= IngestPolicy.Max) return TooMany;
        return IsCourtShow(title) && Peak(jobs.Where(j => IsCourtShow(j.Title)).Select(j => (j.Start, j.End)), startMs) >= CourtShows
            ? TooManyCourt : null;
    }

    // One copy of a broadcast is enough, whichever feed it is on. Two stations showing the same episode, or the same film,
    // at the same time count as one broadcast too. When the guide doesn't say which episode it is, both may be booked:
    // two stations often show different cases of a court show side by side. Official IDs settle it when both have one.
    internal static bool Booked(NativeSqlite db, string airingId) => db.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM jobs j JOIN programmes q ON q.id=j.programme_id
          LEFT JOIN guide_airings h ON h.id=q.airing_id LEFT JOIN series_airing_numbers m ON m.airing_id=q.airing_id
          LEFT JOIN guide_airings a ON a.id=?1 LEFT JOIN series_airing_numbers n ON n.airing_id=a.id
          WHERE j.state IN ('scheduled','recording') AND (q.airing_id=?1
            OR (ABS(q.start_ms-a.start_ms)<=300000 AND dvr_fold(q.title)=dvr_fold(a.title)
              AND IFNULL(q.episode_key LIKE 'dd_progid:%' AND a.episode_key LIKE 'dd_progid:%' AND q.episode_key<>a.episode_key,0)=0
              AND ((q.identity='verified' AND a.identity='verified' AND q.episode_key=a.episode_key)
                OR COALESCE(m.booked_number,h.season_number*1000+h.episode_number)=COALESCE(n.number,a.season_number*1000+a.episode_number)
                OR (COALESCE(m.booked_number,h.season_number*1000+h.episode_number,n.number,a.season_number*1000+a.episode_number) IS NULL
                  AND a.subtitle<>'' AND dvr_fold(h.subtitle)=dvr_fold(a.subtitle))
                OR (q.category='movie' AND a.category='movie' AND ABS((q.end_ms-q.start_ms)-(a.end_ms-a.start_ms))<=1800000)))))
        """, airingId) == 1;

    // Overlap is highest just as some show starts, so those moments are the only ones to check.
    private static int Peak(IEnumerable<(long Start, long End)> jobs, long startMs)
    {
        var list = jobs.ToArray();
        return list.Select(j => Math.Max(j.Start, startMs)).Distinct()
            .Select(at => list.Count(j => j.Start <= at && j.End > at)).DefaultIfEmpty(0).Max();
    }

    internal static bool IsCourtShow(string title) => Court().IsMatch(title) && !NotCourt().IsMatch(title);

    [GeneratedRegex(@"\b(judge|court|hot bench|judy justice|tribunal justice|supreme justice|relative justice|equal justice|justice for (the people|all with))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Court();
    // Sitcoms, films and sport that only sound like court shows.
    [GeneratedRegex(@"\b(night court|judge dredd|judge dee|food court|cent(re|er) court|court of (owls|thorns)|squash court|on court)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotCourt();
}
