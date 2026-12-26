using System.Text.RegularExpressions;

namespace Dvr.Host;

internal static partial class GuideCollisionGuard
{
    // A case-insensitive lookup identifies candidates for inspection only. Programme
    // membership stays bound to the provider's exact, case-sensitive guide ID.
    internal static void Initialize(NativeSqlite db) => db.Transaction(() =>
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS guide_mapping_conflicts(channel_id TEXT PRIMARY KEY,source_id TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS conflicts_source ON guide_mapping_conflicts(source_id);
            CREATE TABLE IF NOT EXISTS guide_collision_scans(source_id TEXT PRIMARY KEY,generation INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS current_guide_case ON channels(source_id,guide_key COLLATE NOCASE,last_seen_generation);
            CREATE VIEW IF NOT EXISTS guide_eligible_channels AS SELECT c.* FROM channels c
              WHERE NOT EXISTS(SELECT 1 FROM guide_mapping_conflicts q WHERE q.channel_id=c.id);
            """);
        foreach(var s in db.Query("""
            SELECT s.id,s.catalog_generation FROM sources s LEFT JOIN guide_collision_scans x ON x.source_id=s.id
            WHERE s.catalog_generation>0 AND (x.generation IS NULL OR x.generation<>s.catalog_generation)
            """))
            Rebuild(db,(string)s["id"]!, (long)s["catalog_generation"]!,CancellationToken.None);
        // An earlier build can have the current scan generation and a manually detached anchor.
        foreach (var source in db.Query("""
            SELECT DISTINCT s.id,s.catalog_generation FROM channels c JOIN sources s ON s.id=c.source_id
            WHERE c.guide_override_state IN ('cleared','manual') AND c.guide_key IS NOT c.suggested_guide_key
            """))
            RepairEditedAnchors(db,(string)source["id"]!, (long)source["catalog_generation"]!,CancellationToken.None);
        return true;
    });

    internal static void Rebuild(NativeSqlite db,string sourceId,long generation,CancellationToken ct)
    {
        if(!db.IsInTransaction)throw new InvalidOperationException("catalog-transaction-required");
        // Channels the owner matched say nothing about which station the provider meant, so they are
        // left out: accepting a match must never set one of the provider's own channels aside.
        var groups=db.Query("""
            WITH accepted AS (
              SELECT channel_id,guide_key FROM guide_match_choices WHERE source_id=? AND state='accepted'
            ), provided AS (
              SELECT c.guide_key FROM channels c WHERE c.source_id=? AND c.last_seen_generation=? AND c.catalog_state='active' AND c.guide_key IS NOT NULL
                AND c.id NOT IN (SELECT channel_id FROM accepted)
            ), variants AS (
              SELECT g.guide_key FROM source_guides g WHERE g.source_id=? AND g.generation=?
                AND (g.guide_key NOT IN (SELECT guide_key FROM accepted) OR g.guide_key IN (SELECT guide_key FROM provided))
              UNION SELECT guide_key FROM provided
            ), keys AS (
              SELECT guide_key,COUNT(*) AS variants FROM variants GROUP BY guide_key COLLATE NOCASE
            )
            SELECT k.guide_key,k.variants FROM keys k JOIN channels c ON c.guide_key=k.guide_key COLLATE NOCASE
            WHERE c.source_id=? AND c.last_seen_generation=? AND c.catalog_state='active'
            GROUP BY k.guide_key COLLATE NOCASE HAVING k.variants>1 OR COUNT(*)>1
            """,sourceId,sourceId,generation,sourceId,generation,sourceId,generation);
        var excluded=new HashSet<string>(StringComparer.Ordinal);
        foreach(var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var key=(string)group["guide_key"]!;
            var collision=(long)group["variants"]!>1;
            var suffix=CountrySuffix().Match(key);
            if(!collision&&!suffix.Success)continue;
            var country=suffix.Success?suffix.Groups[1].Value.ToUpperInvariant():"";
            var brand=Fold(suffix.Success?key[..suffix.Index]:key);
            var members=db.Query("""
                SELECT c.id,c.name,p.name AS alias FROM channels c LEFT JOIN feed_presentations p
                  ON p.channel_id=c.id AND +p.source_id=c.source_id AND +p.generation=c.last_seen_generation
                WHERE c.source_id=? AND c.guide_key=? COLLATE NOCASE AND c.last_seen_generation=? AND c.catalog_state='active'
                  AND NOT EXISTS(SELECT 1 FROM guide_match_choices m WHERE m.channel_id=c.id AND m.state='accepted')
                """,sourceId,key,generation);
            bool corroborated=false;
            var disputed=new HashSet<string>(StringComparer.Ordinal);
            foreach(var m in members)
            {
                var matched=brand.Length>=2&&brand.Any(char.IsLetter)&&Matches(brand,country,(string)m["name"]!)&&
                    (m["alias"] is not string alias||Matches(brand,country,alias));
                if(matched)corroborated=true;
                else disputed.Add((string)m["id"]!);
            }
            if(collision || corroborated)excluded.UnionWith(disputed);
        }
        db.Execute("DELETE FROM guide_mapping_conflicts WHERE source_id=?",sourceId);
        foreach(var channel in excluded)
            db.Execute("INSERT INTO guide_mapping_conflicts(channel_id,source_id) VALUES(?,?)",channel,sourceId);
        if(excluded.Count>0)
        {
            // Keep the stable canonical guide ID. When its old anchor is disputed,
            // bind its display/player anchor only to an independently eligible member.
            db.Execute("""
                UPDATE source_guides AS g SET anchor_channel_id=(
                  SELECT c.id FROM guide_eligible_channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
                    AND c.suggested_guide_key=g.guide_key AND c.catalog_state='active' AND c.last_seen_generation=g.generation
                    ORDER BY c.id LIMIT 1)
                WHERE g.source_id=? AND g.generation=? AND EXISTS(
                  SELECT 1 FROM guide_mapping_conflicts q WHERE q.channel_id=g.anchor_channel_id)
                  AND EXISTS(SELECT 1 FROM guide_eligible_channels c WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
                    AND c.suggested_guide_key=g.guide_key AND c.catalog_state='active' AND c.last_seen_generation=g.generation)
                """,sourceId,generation);
        }
        RepairEditedAnchors(db, sourceId, generation, ct);
        GuideMatch.KeepAccepted(db, sourceId);
        db.Execute("INSERT INTO guide_collision_scans(source_id,generation) VALUES(?,?) ON CONFLICT(source_id) DO UPDATE SET generation=excluded.generation",sourceId,generation);
    }

    private static void RepairEditedAnchors(NativeSqlite db, string sourceId, long generation, CancellationToken ct)
    {
        var rows = db.Query("""
            SELECT DISTINCT g.id,g.guide_key,anchor.name,anchor.guide_key IS NOT g.guide_key AS detached,
                   edited.name AS edited_name
            FROM channels edited JOIN source_guides g ON g.source_id=edited.source_id AND g.guide_key=edited.suggested_guide_key
            JOIN channels anchor ON anchor.id=g.anchor_channel_id AND anchor.source_id=g.source_id
            WHERE edited.source_id=? AND g.generation=? AND edited.guide_override_state IN ('cleared','manual')
              AND edited.guide_key IS NOT g.guide_key
            """,sourceId,generation);
        foreach (var group in rows.GroupBy(row => (string)row["id"]!))
        {
            ct.ThrowIfCancellationRequested();
            var row = group.First();
            var key = (string)row["guide_key"]!;
            var station = (string)row["name"]!;
            bool detached = (long)row["detached"]! == 1;
            // An unrelated user edit in the same provider group cannot redefine this station.
            if (!group.Any(edit => SameStation(key,station,(string)edit["edited_name"]!))) continue;
            string? replacement = null;
            foreach (var member in db.Query("""
                SELECT c.id,c.name FROM guide_eligible_channels c
                WHERE c.source_id=? AND c.last_seen_generation=? AND c.catalog_state='active' AND c.guide_key=?
                  AND c.suggested_guide_key=? AND c.guide_override_state<>'cleared'
                ORDER BY c.enabled DESC,c.id
                """,sourceId,generation,key,key))
            {
                var id = (string)member["id"]!;
                if (SameStation(key,station,(string)member["name"]!)) replacement ??= id;
                else db.Execute("INSERT OR IGNORE INTO guide_mapping_conflicts(channel_id,source_id) VALUES(?,?)",id,sourceId);
            }
            if (detached && replacement is not null)
                db.Execute("UPDATE source_guides SET anchor_channel_id=? WHERE id=? AND source_id=?",replacement,group.Key,sourceId);
        }
    }

    internal static bool SameStation(string exactGuideKey,string first,string second)
    {
        if(DvrStore.SameFallbackChannel(first,second)) return true;
        // Callers already require the same exact source and guide row. A geographic
        // prefix or video-quality tag may vary when both labels independently identify it.
        var suffix=CountrySuffix().Match(exactGuideKey);
        if(!suffix.Success)return false;
        var brand=Fold(exactGuideKey[..suffix.Index]);
        var country=suffix.Groups[1].Value.ToUpperInvariant();
        return brand.Length>=2 && brand.Any(char.IsLetter) && Matches(brand,country,first) && Matches(brand,country,second);
    }

    private static bool Matches(string brand,string country,string label)
    {
        var clean=Footnote().Replace(label," ").Replace("+"," PLUS ",StringComparison.Ordinal).ToUpperInvariant();
        var words=Parts().Matches(clean).Select(m=>m.Value).ToArray();
        int first=0,last=words.Length;
        bool Decoration(string word) => word is "HD" or "SD" or "FHD" or "UHD" or "4K" or "720P" or "1080P" or "2160P" or "H264" or "H265" or "HEVC"
            || word==country || country is "GB" or "UK" && word is "GB" or "UK" || country=="US" && word=="USA";
        while(first<last && Decoration(words[first]))first++;
        while(last>first && Decoration(words[last-1]))last--;
        return string.Concat(words[first..last])==brand;
    }
    private static string Fold(string text) => string.Concat(Parts().Matches(text.Replace("+"," PLUS ",StringComparison.Ordinal).ToUpperInvariant()).Select(m=>m.Value));
    [GeneratedRegex(@"\.([a-z]{2})$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)] private static partial Regex CountrySuffix();
    [GeneratedRegex(@"[\p{L}\p{Nd}]+",RegexOptions.CultureInvariant)] private static partial Regex Parts();
    [GeneratedRegex(@"\(\s*[SAH]\s*\)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)] private static partial Regex Footnote();
}
