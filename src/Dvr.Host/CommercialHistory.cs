using System.Globalization;
using System.Runtime.InteropServices;

namespace Dvr.Host;

// Remembers the sound pattern and cut list of recent recordings (about 0.3 MB each).
internal static class CommercialHistory
{
    internal const int Remembered = 150;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS commercial_history(recording_id TEXT PRIMARY KEY,title_fold TEXT NOT NULL,duration REAL NOT NULL,
          kept REAL NOT NULL,floor REAL NOT NULL,keep_ranges TEXT NOT NULL,sound TEXT NOT NULL,learned_ms INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS commercial_history_recent ON commercial_history(learned_ms DESC);
        """);

    internal static void Save(DvrStore store, string recordingId, string title, double duration, double floor,
        IReadOnlyList<(double Start, double End)> keep, uint[] sound, long nowMs) => store.Db.Transaction(() =>
    {
        store.Db.Execute("""
            INSERT INTO commercial_history(recording_id,title_fold,duration,kept,floor,keep_ranges,sound,learned_ms) VALUES(?,?,?,?,?,?,?,?)
            ON CONFLICT(recording_id) DO UPDATE SET duration=excluded.duration,kept=excluded.kept,floor=excluded.floor,
              keep_ranges=excluded.keep_ranges,sound=excluded.sound,learned_ms=excluded.learned_ms
            """, recordingId, FindFold.Normalize(title), duration, CommercialLearning.Length(keep), floor,
            string.Join(' ', keep.Select(range => FormattableString.Invariant($"{range.Start:0.###}-{range.End:0.###}"))),
            Convert.ToBase64String(MemoryMarshal.AsBytes<uint>(sound)), nowMs);
        store.Db.Execute("""
            DELETE FROM commercial_history WHERE recording_id NOT IN
              (SELECT recording_id FROM commercial_history ORDER BY learned_ms DESC,recording_id LIMIT ?)
            """, Remembered);
        return 0;
    });

    // Loaded one at a time: the whole library would be tens of megabytes.
    // A cut below its floor lost part of the show, so its breaks are not evidence of adverts.
    internal static IEnumerable<CommercialLearning.Known> Others(DvrStore store, string recordingId)
    {
        foreach (var id in store.Db.Query("SELECT recording_id FROM commercial_history WHERE recording_id<>? AND kept>=floor ORDER BY learned_ms DESC", recordingId)
            .Select(row => (string)row["recording_id"]!).ToArray())
            if (store.Db.Query("SELECT keep_ranges,sound FROM commercial_history WHERE recording_id=?", id).SingleOrDefault() is { } row)
                yield return new(MemoryMarshal.Cast<byte, uint>(Convert.FromBase64String((string)row["sound"]!)).ToArray(), Ranges((string)row["keep_ranges"]!));
    }

    internal static double? Expected(DvrStore store, string recordingId, string title, double duration, int since = 0) =>
        CommercialLearning.Expected(store.Db.Query("""
            SELECT duration,kept,floor FROM commercial_history WHERE title_fold=? AND recording_id<>?
              AND (?=0 OR recording_id IN (SELECT recording_id FROM commercial_exports WHERE attempt_version>=?)) ORDER BY learned_ms DESC LIMIT 12
            """, FindFold.Normalize(title), recordingId, since, since)
            .Select(row => (Convert.ToDouble(row["duration"]), Convert.ToDouble(row["kept"]), Convert.ToDouble(row["floor"]))).ToArray(), duration);

    internal static List<(double Start, double End)> Ranges(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(part => part.Split('-')).Select(part => (double.Parse(part[0], CultureInfo.InvariantCulture), double.Parse(part[1], CultureInfo.InvariantCulture))).ToList();
}
