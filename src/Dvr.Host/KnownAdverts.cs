using System.Runtime.InteropServices;

namespace Dvr.Host;

// Adverts and promos the DVR has heard in the breaks of three recordings. They stay known after those recordings are
// forgotten, so one that comes back months later is cut the first time.
internal static class KnownAdverts
{
    internal const int Remembered = 3000;
    private const int Rate = AudioFingerprint.FramesPerSecond, Shortest = 5 * Rate, Longest = 130 * Rate;

    // Where a known advert is heard in a recording, in frames.
    internal readonly record struct Heard(long Id, int Start, int End);

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS commercial_adverts(id INTEGER PRIMARY KEY,sound TEXT NOT NULL,seen INTEGER NOT NULL DEFAULT 1,first_ms INTEGER NOT NULL,last_ms INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS commercial_adverts_recent ON commercial_adverts(last_ms DESC);
        """);

    internal static List<Heard> Find(DvrStore store, uint[] sound)
    {
        var index = AudioFingerprint.Index(sound);
        var heard = new List<Heard>();
        foreach (var row in store.Db.Query("SELECT id,sound FROM commercial_adverts"))
        {
            var advert = MemoryMarshal.Cast<byte, uint>(Convert.FromBase64String((string)row["sound"]!)).ToArray();
            foreach (var match in AudioFingerprint.FindMatches(advert, sound, index, Shortest))
                // A short jingle at the end of two different adverts is not the advert.
                if (match.End - match.Start >= Math.Min(8 * Rate, advert.Length * 6 / 10)) heard.Add(new((long)row["id"]!, match.Start + match.Offset, match.End + match.Offset));
        }
        return heard;
    }

    // votes: from other recordings only, so an advert can't prove itself.
    internal static void Learn(DvrStore store, uint[] sound, IReadOnlyList<(double Start, double End)> keep, CommercialLearning.Votes votes, IReadOnlyList<Heard> heard, long now) => store.Db.Transaction(() =>
    {
        var covered = new bool[sound.Length];
        foreach (var advert in heard.GroupBy(x => x.Id))
        {
            int cut = 0, kept = 0;
            foreach (var place in advert)
                for (var i = place.Start; i < Math.Min(place.End, sound.Length); i++) { covered[i] = true; if (votes.Kept[i] > votes.Cut[i]) kept++; else cut++; }
            // Most recordings kept this sound: it belongs to a show.
            if (kept > cut) store.Db.Execute("DELETE FROM commercial_adverts WHERE id=?", advert.Key);
            else store.Db.Execute("UPDATE commercial_adverts SET seen=seen+1,last_ms=? WHERE id=?", now, advert.Key);
        }
        if (keep.Count < 2) return 0;
        double first = keep[0].Start, last = keep[^1].End;
        foreach (var advert in CommercialLearning.Remove(CommercialLearning.RepeatedAds(votes, CommercialLearning.OtherRecordingsNeeded), keep))
        {
            if (advert.Start < first || advert.End > last) continue;
            int start = (int)(advert.Start * Rate), end = Math.Min(sound.Length, (int)(advert.End * Rate));
            while (start < end)
            {
                while (start < end && covered[start]) start++;
                var stop = start; while (stop < end && !covered[stop] && stop - start < Longest) stop++;
                if (stop - start >= Shortest) store.Db.Execute("INSERT INTO commercial_adverts(sound,first_ms,last_ms) VALUES(?,?,?)",
                    Convert.ToBase64String(MemoryMarshal.AsBytes<uint>(sound.AsSpan(start, stop - start))), now, now);
                start = stop;
            }
        }
        store.Db.Execute("DELETE FROM commercial_adverts WHERE id NOT IN (SELECT id FROM commercial_adverts ORDER BY last_ms DESC,id DESC LIMIT ?)", Remembered);
        return 0;
    });
}
