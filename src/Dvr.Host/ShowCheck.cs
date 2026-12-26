using System.Runtime.InteropServices;

namespace Dvr.Host;

// After a recording ends, checks that it is the show that was booked and that all of it is there.
// It only raises a flag for the owner. Nothing is held back or deleted because of it.
internal static class ShowCheck
{
    internal const string OtherShow = "other-show-listed", OtherSound = "sounds-like-another-show", Short = "much-shorter-than-listed",
        Still = "picture-stood-still", Quiet = "no-sound-for-long", WontPlay = "file-wont-play";
    internal const double ShortFraction = 0.85;
    private const int MinimumMatch = 8 * AudioFingerprint.FramesPerSecond;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS recording_checks(recording_id TEXT PRIMARY KEY,code TEXT,detail TEXT,checked_ms INTEGER NOT NULL,
          sound_checked INTEGER NOT NULL DEFAULT 0,dismissed INTEGER NOT NULL DEFAULT 0);
        """);

    internal static void Run(DvrStore store, long now, CancellationToken ct)
    {
        foreach (var row in store.Db.Query("""
            SELECT r.id,r.title FROM recordings r JOIN jobs j ON j.id=r.job_id
            WHERE r.status IN ('complete','partial') AND r.has_media=1 AND r.deletion_state='none' AND r.finished_ms BETWEEN ? AND ?
              AND NOT EXISTS(SELECT 1 FROM recording_checks k WHERE k.recording_id=r.id) LIMIT 50
            """, now - 3L * 86_400_000, now - 60_000))
        {
            var id = (string)row["id"]!;
            var found = Listed(store, id) is { } other ? (OtherShow, other) : !RecordingTimes.Stopped(store.Db, id) && Coverage(store, id) is { } share && share < ShortFraction
                ? (Short, FormattableString.Invariant($"{share * 100:0}")) : Bad(store, id, PictureWatch.Frozen, Still) ?? Bad(store, id, PictureWatch.Silent, Quiet);
            store.Db.Execute("INSERT OR IGNORE INTO recording_checks(recording_id,code,detail,checked_ms) VALUES(?,?,?,?)", id, found?.Item1, found?.Item2, now);
        }
        // The sound is only known once the ad finder has been through the recording.
        foreach (var row in store.Db.Query("""
            SELECT k.recording_id,h.title_fold FROM recording_checks k JOIN commercial_history h ON h.recording_id=k.recording_id
            WHERE k.sound_checked=0 AND k.dismissed=0 ORDER BY k.checked_ms LIMIT 1
            """))
        {
            var id = (string)row["recording_id"]!;
            var other = SoundsLike(store, id, (string)row["title_fold"]!, ct);
            store.Db.Execute("UPDATE recording_checks SET sound_checked=1,code=CASE WHEN ? IS NULL THEN code ELSE COALESCE(code,?) END,detail=CASE WHEN code IS NULL THEN ? ELSE detail END WHERE recording_id=?",
                other, OtherSound, other, id);
        }
    }

    // The share of the listed show that was saved. Minutes before the owner booked it are not missing.
    internal static double? Coverage(DvrStore store, string recordingId)
    {
        var row = store.Db.Query("""
            SELECT MAX(p.start_ms,j.created_ms) AS from_ms,p.end_ms,
              (SELECT COALESCE(SUM(s.duration_seconds),0.0) FROM recording_segments s WHERE s.recording_id=r.id) AS seconds
            FROM recordings r JOIN jobs j ON j.id=r.job_id JOIN programmes p ON p.id=j.programme_id WHERE r.id=?
            """, recordingId).SingleOrDefault();
        if (row is null || (long)row["end_ms"]! - (long)row["from_ms"]! < 60_000) return null;
        return Convert.ToDouble(row["seconds"]) * 1000 / ((long)row["end_ms"]! - (long)row["from_ms"]!);
    }

    // The picture check found the picture standing still, or no sound, for two minutes in all, or a tenth of a short show.
    private static (string Code, string Detail)? Bad(DvrStore store, string recordingId, string cause, string code)
    {
        var row = store.Db.Query("""
            SELECT (SELECT COALESCE(SUM(g.end_ms-g.start_ms),0) FROM gaps g WHERE g.recording_id=j.recording_id AND g.cause=?)/1000.0 AS seconds,(j.end_ms-j.start_ms)/1000.0 AS listed
            FROM jobs j WHERE j.recording_id=?
            """, cause, recordingId).SingleOrDefault();
        if (row is null) return null;
        var seconds = Convert.ToDouble(row["seconds"]);
        return seconds > 0 && seconds >= Math.Min(120, Convert.ToDouble(row["listed"]) / 10) ? (code, FormattableString.Invariant($"{Math.Max(1, seconds / 60):0}")) : null;
    }

    // Guides are corrected after the fact. Returns the title the guide now gives for the time that was recorded.
    internal static string? Listed(DvrStore store, string recordingId)
    {
        var rows = store.Db.Query("""
            SELECT p.title AS booked,p.start_ms AS booked_start,p.end_ms AS booked_end,a.title,a.start_ms,a.end_ms
            FROM recordings r JOIN jobs j ON j.id=r.job_id JOIN programmes p ON p.id=j.programme_id JOIN channels c ON c.id=j.channel_id
            JOIN source_guides g ON g.source_id=c.source_id AND g.guide_key=c.guide_key
            JOIN guide_airings a ON a.guide_id=g.id AND a.current=1 AND a.start_ms<p.end_ms AND a.end_ms>p.start_ms
            WHERE r.id=? AND p.end_ms>p.start_ms
            """, recordingId);
        if (rows.Count == 0) return null;
        var booked = (string)rows[0]["booked"]!;
        long start = (long)rows[0]["booked_start"]!, end = (long)rows[0]["booked_end"]!;
        double Share(IReadOnlyDictionary<string, object?> r) => (double)(Math.Min(end, (long)r["end_ms"]!) - Math.Max(start, (long)r["start_ms"]!)) / (end - start);
        // "Hockey" and "Hockey: Leafs at Habs" are the same show described twice.
        if (rows.Any(r => FindFold.SameShow((string)r["title"]!, booked))) return null;
        return rows.Where(r => Share(r) >= 0.6).Select(r => (string)r["title"]!).FirstOrDefault();
    }

    // Theme music repeats in every episode. Nothing in common with the show's own earlier recordings, but plenty
    // with two recordings of one other show, means the other show was on.
    private static string? SoundsLike(DvrStore store, string id, string title, CancellationToken ct)
    {
        if (Sound(store, id) is not { } mine) return null;
        var index = AudioFingerprint.Index(mine.Frames);
        bool Alike(string other)
        {
            ct.ThrowIfCancellationRequested();
            return Sound(store, other) is { } theirs && AudioFingerprint.FindMatches(theirs.Frames, mine.Frames, index, MinimumMatch)
                .Any(m => InShow(theirs, m.Start, m.End) && InShow(mine, m.Start + m.Offset, m.End + m.Offset));
        }
        var known = store.Db.Query("""
            SELECT h.recording_id,h.title_fold FROM commercial_history h WHERE h.recording_id<>? AND h.kept>=h.floor
              AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=h.recording_id AND v.reason='wrong-programme')
            ORDER BY h.learned_ms DESC
            """, id).GroupBy(r => (string)r["title_fold"]!).ToDictionary(g => g.Key, g => g.Select(r => (string)r["recording_id"]!).ToArray());
        if (!known.TryGetValue(title, out var own) || own.Length < 3 || own.Take(4).Any(Alike)) return null;
        foreach (var (other, recordings) in known)
            if (other != title && recordings.Length >= 2 && recordings.Take(2).All(Alike))
                return store.Db.Scalar<string>("SELECT title FROM recordings WHERE id=?", recordings[0]) ?? other;
        return null;
    }

    // The same advert or station jingle turns up in many shows, so only sound inside the kept parts counts.
    private static bool InShow(CommercialLearning.Known sound, int start, int end) => sound.Keep.Any(k =>
        start >= k.Start * AudioFingerprint.FramesPerSecond && end <= k.End * AudioFingerprint.FramesPerSecond);

    private static CommercialLearning.Known? Sound(DvrStore store, string id) =>
        store.Db.Query("SELECT keep_ranges,sound FROM commercial_history WHERE recording_id=?", id).SingleOrDefault() is { } row
            ? new(MemoryMarshal.Cast<byte, uint>(Convert.FromBase64String((string)row["sound"]!)).ToArray(), CommercialHistory.Ranges((string)row["keep_ranges"]!)) : null;

    internal static object Report(DvrStore store) => new
    {
        flags = store.Db.Query("""
            SELECT k.recording_id,k.code,k.detail,r.title,r.finished_ms FROM recording_checks k JOIN recordings r ON r.id=k.recording_id
            WHERE k.code IS NOT NULL AND k.dismissed=0 AND r.deletion_state='none'
              AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=r.id)
            ORDER BY r.finished_ms DESC LIMIT 100
            """).Select(r => new { recordingId = r["recording_id"], code = r["code"], title = r["title"], finishedMs = r["finished_ms"], text = Text((string)r["code"]!, r["detail"] as string) })
    };

    internal static string Text(string code, string? detail) => code switch
    {
        OtherShow => $"The guide now says \u201c{detail}\u201d was on at this time.",
        OtherSound => $"This sounds like \u201c{detail}\u201d, not like earlier recordings of this show.",
        Still => $"The picture stood still for about {Minutes(detail)}.",
        WontPlay => "The file doesn\u2019t play properly.",
        Quiet => $"There was no sound for about {Minutes(detail)}.",
        _ => $"Only about {detail}% of the show was saved."
    };

    private static string Minutes(string? count) => count == "1" ? "a minute" : count + " minutes";

    internal static object Dismiss(DvrStore store, string id)
    {
        if (store.Db.Execute("UPDATE recording_checks SET dismissed=1 WHERE recording_id=? AND code IS NOT NULL", id) == 0)
            throw new FindException(404, "recording-check-not-found");
        return Report(store);
    }
}
