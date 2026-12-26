using System.Globalization;
using System.Text.RegularExpressions;

namespace Dvr.Host;

// Number evidence is scoped to series scheduling. It never becomes a capture or guide identity.
internal static partial class SeriesEpisodeNumbers
{
    [GeneratedRegex(@"\AS([0-9]{2}) E([0-9]{1,3})(?:\z| +(?!(?i:(?:and|to|through) +(?:S?[0-9]|E[0-9])|[SE][0-9]|[0-9]|[-–—/+&,]))\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex SingleEpisodePrefix();

    private static int? Number(object? value) => value is long number ? checked((int)number) : null;

    internal static void Initialize(NativeSqlite db) => db.Transaction(() =>
    {
        if (db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='series_airing_numbers')")==1)
            return;
        db.Execute("""
            CREATE TABLE series_airing_numbers(airing_id TEXT PRIMARY KEY REFERENCES guide_airings(id) ON DELETE CASCADE,
              number INTEGER, booked_number INTEGER);
            CREATE INDEX series_airing_number ON series_airing_numbers(number);
            CREATE INDEX series_booked_number ON series_airing_numbers(booked_number);
            CREATE TRIGGER series_save_booked_number AFTER INSERT ON jobs WHEN NEW.programme_id IS NOT NULL BEGIN
              UPDATE series_airing_numbers SET booked_number=number
              WHERE airing_id=(SELECT airing_id FROM programmes WHERE id=NEW.programme_id) AND booked_number IS NULL;
            END;
            """);
        foreach (var row in db.Query("""
            SELECT id,substr(description,1,120) AS prefix,season_number,episode_number,episode_key
            FROM guide_airings WHERE current=1 AND
              (description GLOB 'S[0-9][0-9] E[0-9]*' OR (episode_key IS NOT NULL AND season_number IS NOT NULL AND episode_number IS NOT NULL))
            """))
            Observe(db,(string)row["id"]!,row["prefix"] as string,Number(row["season_number"]),Number(row["episode_number"]),row["episode_key"] as string);
        db.Execute("""
            UPDATE series_airing_numbers SET booked_number=number WHERE airing_id IN
              (SELECT p.airing_id FROM jobs j JOIN programmes p ON p.id=j.programme_id);
            """);
    });

    // Listings already marked with the new generation didn't change, and neither did their number.
    internal static void BeforePublication(NativeSqlite db, string sourceId, long generation)
    {
        const string Current = " AND airing_id IN (SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.source_id=? AND a.current=1 AND a.generation<>?)";
        db.Execute("DELETE FROM series_airing_numbers WHERE booked_number IS NULL"+Current,sourceId,generation);
        db.Execute("UPDATE series_airing_numbers SET number=NULL WHERE booked_number IS NOT NULL"+Current,sourceId,generation);
    }

    internal static void Observe(NativeSqlite db, string id, string? description, int? season, int? episode, string? officialKey)
    {
        if (officialKey is null || season is null || episode is null)
        {
            if (description is null || !description.StartsWith('S')) return;
            var match=SingleEpisodePrefix().Match(description);
            if (!match.Success) return;
            var describedSeason=int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture);
            var describedEpisode=int.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture);
            if ((season.HasValue && season!=describedSeason) || (episode.HasValue && episode!=describedEpisode)) return;
            season=describedSeason;
            episode=describedEpisode;
        }
        if (season is <1 or >99 || episode is <1 or >999) return;
        db.Execute("""
            INSERT INTO series_airing_numbers(airing_id,number) VALUES(?,?)
            ON CONFLICT(airing_id) DO UPDATE SET number=excluded.number
            """,id,season*1000+episode);
    }
}
