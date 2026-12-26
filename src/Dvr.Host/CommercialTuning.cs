namespace Dvr.Host;

internal enum AdSetting { Gentle, Normal, Thorough }

// How hard the ad cutter looks for breaks, decided for each show from how its last recordings came out.
// Whatever the setting, a copy that keeps less than 60% of the show is never made and the full recording stays.
internal static class CommercialTuning
{
    internal const string Cut = "cut", NoBreaks = "no-breaks", TooShort = "too-short";
    private const int Looked = 6, Needed = 3;
    // About 70% of an hour of television is the programme. A show that usually keeps more still has adverts in it.
    internal const double UsualKeptFraction = 0.72;

    internal sealed record Outcome(string Result, double Kept, AdSetting Setting);
    internal sealed record Show(string Title, AdSetting Setting, int Recordings, double Kept);

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS commercial_outcomes(recording_id TEXT PRIMARY KEY,title TEXT NOT NULL,title_fold TEXT NOT NULL,
          result TEXT NOT NULL,kept REAL NOT NULL,setting TEXT NOT NULL,at_ms INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS commercial_outcomes_show ON commercial_outcomes(title_fold,at_ms DESC);
        INSERT OR IGNORE INTO commercial_outcomes(recording_id,title,title_fold,result,kept,setting,at_ms)
          SELECT h.recording_id,r.title,h.title_fold,'cut',h.kept/h.duration,'Normal',h.learned_ms FROM commercial_history h JOIN recordings r ON r.id=h.recording_id WHERE h.duration>0;
        """);

    // The feed that was really captured; a backup feed can carry another picture. Earlier results get theirs once.
    internal static void Migrate(DvrStore store)
    {
        store.TryMigrate("ALTER TABLE commercial_outcomes ADD COLUMN channel TEXT");
        foreach (var row in store.Db.Query("SELECT recording_id FROM commercial_outcomes WHERE channel IS NULL"))
            store.Db.Execute("UPDATE commercial_outcomes SET channel=? WHERE recording_id=?", Captured(store, (string)row["recording_id"]!), row["recording_id"]);
    }

    internal static string Captured(DvrStore store, string recordingId)
    {
        var channel = store.Db.Scalar<string>("SELECT capture_channel_id FROM recording_epochs WHERE recording_id=? ORDER BY epoch LIMIT 1", recordingId);
        return channel is null or BackupProvider.Channel
            ? (channel is null ? "" : "backup-") + (store.Db.Scalar<string>("SELECT channel_id FROM jobs WHERE recording_id=?", recordingId) ?? recordingId) : channel;
    }

    // Newest first.
    internal static AdSetting Decide(IReadOnlyList<Outcome> outcomes)
    {
        var last = outcomes.Take(Looked).ToArray();
        // Cutting into the show is the worse mistake, so two of those are enough, and being gentle goes on for as long as that comes out right.
        if (last.Count(x => x.Result == TooShort || x is { Result: Cut, Setting: AdSetting.Gentle, Kept: <= 0.8 }) >= 2) return AdSetting.Gentle;
        if (last.Length < Needed) return AdSetting.Normal;
        var cut = last.Where(x => x.Result == Cut).Select(x => x.Kept).Order().ToArray();
        // A show without breaks, or on a channel without them, has nothing to look harder for.
        if (cut.Length * 2 <= last.Length || last.Any(x => x.Result == TooShort)) return AdSetting.Normal;
        // Looking harder and now coming out right is a reason to go on doing so, not to stop.
        var thorough = last.Count(x => x.Setting == AdSetting.Thorough) * 2 > last.Length;
        return cut[(cut.Length - 1) / 2] > UsualKeptFraction || thorough ? AdSetting.Thorough : AdSetting.Normal;
    }

    // A show the DVR doesn't know yet starts with what the other shows on its channel taught.
    internal static AdSetting For(DvrStore store, string recordingId, string title, string? channel = null)
    {
        var show = Read(store, FindFold.Normalize(title), recordingId);
        return show.Length >= Needed || channel is null || Decide(show) != AdSetting.Normal ? Decide(show) : Decide(Read(store, channel, recordingId, "channel"));
    }

    // The part of a recording that is usually adverts on this channel. Null until three recordings came from it.
    internal static double? UsualAds(DvrStore store, string recordingId, string? channel, int since = 0)
    {
        if (channel is null) return null;
        var kept = Read(store, channel, recordingId, "channel", since).Where(x => x.Result != TooShort).Take(12).Select(x => x.Kept).Order().ToArray();
        return kept.Length < Needed ? null : 1 - kept[(kept.Length - 1) / 2];
    }

    // Cuts of this version and later. Earlier ones often left whole breaks in.
    private const int LooksHarder = 7;

    // Whether a cut looks wrong for this show and channel. What an earlier version cut can show that too little was found,
    // but not that too much was: finding more than it did is the point.
    internal static Func<IReadOnlyList<(double Start, double End)>, string?> Doubt(DvrStore store, string recordingId, string title, string? channel, double duration, double floor)
    {
        double? Show(int since) => CommercialHistory.Expected(store, recordingId, title, duration, since);
        double? Ads(int since) => UsualAds(store, recordingId, channel, since);
        var (show, ads, newShow, newAds) = (Show(0), Ads(0), Show(LooksHarder), Ads(LooksHarder));
        return keep => CommercialLearning.Doubt(keep, duration, floor, show, ads) == CommercialLearning.TooLittle ? CommercialLearning.TooLittle
            : CommercialLearning.Doubt(keep, duration, floor, newShow, newAds) == CommercialLearning.TooMuch ? CommercialLearning.TooMuch : null;
    }

    internal static void Save(DvrStore store, string recordingId, string title, string result, double kept, AdSetting setting, long now, string? channel = null) => store.Db.Execute("""
        INSERT INTO commercial_outcomes(recording_id,title,title_fold,result,kept,setting,at_ms,channel) VALUES(?,?,?,?,?,?,?,?)
        ON CONFLICT(recording_id) DO UPDATE SET result=excluded.result,kept=excluded.kept,setting=excluded.setting,at_ms=excluded.at_ms,channel=excluded.channel
        """, recordingId, title, FindFold.Normalize(title), result, FormattableString.Invariant($"{kept:0.0000}"), setting.ToString(), now, channel);

    // Comskip gives every piece a score and calls it an advert above this number, so lower finds more.
    internal static string Threshold(IEnumerable<string> settings, AdSetting setting)
    {
        var usual = settings.Select(line => line.Split('=', 2)).Where(x => x.Length == 2 && x[0].Trim().Equals("global_threshold", StringComparison.OrdinalIgnoreCase))
            .Select(x => double.TryParse(x[1].Split(';')[0].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0).LastOrDefault(x => x > 0);
        if (usual <= 0) usual = 1.05;
        return FormattableString.Invariant($"global_threshold={usual + setting switch { AdSetting.Gentle => 0.25, AdSetting.Thorough => -0.1, _ => 0 }:0.###}");
    }

    internal static object Report(DvrStore store) => new
    {
        shows = Shows(store).Select(x => new { title = x.Title, setting = x.Setting.ToString().ToLowerInvariant(), recordings = x.Recordings, keptPercent = (int)Math.Round(x.Kept * 100) })
    };

    internal static IReadOnlyList<Show> Shows(DvrStore store) => store.Db.Query("""
        SELECT title_fold,MAX(at_ms) AS last,title FROM commercial_outcomes GROUP BY title_fold ORDER BY last DESC LIMIT 200
        """).Select(row =>
    {
        var outcomes = Read(store, (string)row["title_fold"]!, null);
        var kept = outcomes.Take(Looked).Where(x => x.Result != TooShort).Select(x => x.Kept).Order().ToArray();
        return new Show((string)row["title"]!, Decide(outcomes), outcomes.Length, kept.Length == 0 ? 0 : kept[(kept.Length - 1) / 2]);
    }).ToArray();

    private static Outcome[] Read(DvrStore store, string fold, string? except, string column = "title_fold", int since = 0) => store.Db.Query($"""
        SELECT result,kept,setting FROM commercial_outcomes WHERE {column}=? AND recording_id IS NOT ? AND (?=0 OR recording_id IN (SELECT recording_id FROM commercial_exports WHERE attempt_version>=?)) ORDER BY at_ms DESC,recording_id LIMIT 50
        """, fold, except, since, since).Select(r => new Outcome((string)r["result"]!, Convert.ToDouble(r["kept"], System.Globalization.CultureInfo.InvariantCulture), Enum.Parse<AdSetting>((string)r["setting"]!))).ToArray();
}
