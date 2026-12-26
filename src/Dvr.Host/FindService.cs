using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dvr.Host;

internal sealed class FindService(DvrStore store)
{
    private const long Week = 604800000;
    private const long MaximumTime = 253402300799999;
    private const long MinimumTime = -62135596800000;
    private static readonly JsonSerializerOptions CursorJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 4
    };

    // All variable values are bound parameters. The only composed SQL fragments
    // below are these private, constant queries, never request text.
    private const string Eligible = """
        WITH input AS (SELECT ? AS lo, ? AS hi, ? AS now, ? AS search),
        matched_guides AS MATERIALIZED (
          SELECT c.source_id,c.guide_key
          FROM input i CROSS JOIN guide_eligible_channels c
          JOIN sources s ON s.id=c.source_id
          WHERE i.search<>'' AND s.enabled=1
            AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
            AND c.last_seen_generation=s.catalog_generation
            AND c.guide_key IS NOT NULL
            AND CASE WHEN i.search='' THEN 0
                     ELSE INSTR(dvr_fold(c.name),i.search) END>0
          UNION
          SELECT c.source_id,c.guide_key
          FROM input i CROSS JOIN sources s
          CROSS JOIN feed_presentations p
          CROSS JOIN guide_eligible_channels c
          WHERE i.search<>'' AND s.enabled=1
            AND p.source_id=s.id AND p.generation=s.catalog_generation
            AND c.id=p.channel_id AND c.source_id=p.source_id
            AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
            AND c.last_seen_generation=s.catalog_generation
            AND c.guide_key IS NOT NULL
            AND p.generation=c.last_seen_generation
            AND CASE WHEN i.search='' THEN 0
                     ELSE INSTR(dvr_fold(p.name),i.search) END>0
        ),
        eligible AS (
          SELECT a.id,a.title,a.category,a.start_ms,a.end_ms,a.identity,
                 a.subtitle,a.description,a.season_number,a.episode_number,
                 a.original_air_date,a.is_new,a.is_repeat,
                 dvr_fold(a.title) AS normal_title,g.id AS guide_id,
                 g.source_id,g.guide_key,s.name AS source_name
          FROM guide_airings a
          JOIN source_guides g ON g.id=a.guide_id
          JOIN sources s ON s.id=g.source_id
          CROSS JOIN input i
          WHERE a.current=1 AND s.enabled=1
            AND a.generation=s.catalog_generation AND g.generation=s.catalog_generation
            AND a.end_ms>i.lo AND a.start_ms<i.hi AND a.end_ms>i.now
            AND EXISTS (
              SELECT 1 FROM guide_eligible_channels c
              WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
                AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
                AND c.last_seen_generation=s.catalog_generation)
            AND (i.search='' OR INSTR(dvr_fold(a.title),i.search)>0
              OR (dvr_title_search(i.search)<>'' AND INSTR(dvr_title_search(a.title),dvr_title_search(i.search))>0)
              OR (g.source_id,g.guide_key) IN (
                SELECT source_id,guide_key FROM matched_guides))
        )
        """;

    // The same choice, for searching the whole guide. Most shows are listed many times, so each title is looked at once
    // and only the listings that match are read.
    private const string Search = """
        WITH input AS (SELECT ? AS lo, ? AS hi, ? AS now, ? AS search),
        matched_guides AS MATERIALIZED (
          SELECT c.source_id,c.guide_key
          FROM input i CROSS JOIN guide_eligible_channels c
          JOIN sources s ON s.id=c.source_id
          WHERE i.search<>'' AND s.enabled=1
            AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
            AND c.last_seen_generation=s.catalog_generation
            AND c.guide_key IS NOT NULL
            AND CASE WHEN i.search='' THEN 0
                     ELSE INSTR(dvr_fold(c.name),i.search) END>0
          UNION
          SELECT c.source_id,c.guide_key
          FROM input i CROSS JOIN sources s
          CROSS JOIN feed_presentations p
          CROSS JOIN guide_eligible_channels c
          WHERE i.search<>'' AND s.enabled=1
            AND p.source_id=s.id AND p.generation=s.catalog_generation
            AND c.id=p.channel_id AND c.source_id=p.source_id
            AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
            AND c.last_seen_generation=s.catalog_generation
            AND c.guide_key IS NOT NULL
            AND p.generation=c.last_seen_generation
            AND CASE WHEN i.search='' THEN 0
                     ELSE INSTR(dvr_fold(p.name),i.search) END>0
        ),
        shown AS MATERIALIZED (
          SELECT g.id,g.source_id,g.guide_key,g.generation FROM source_guides g JOIN sources s ON s.id=g.source_id
          WHERE s.enabled=1 AND g.generation=s.catalog_generation AND EXISTS (
            SELECT 1 FROM guide_eligible_channels c
            WHERE c.source_id=g.source_id AND c.guide_key=g.guide_key
              AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
              AND c.last_seen_generation=s.catalog_generation)
        ),
        titles AS MATERIALIZED (
          SELECT title,normal_title,(search='' OR INSTR(normal_title,search)>0
            OR (dvr_title_search(search)<>'' AND INSTR(dvr_title_search(title),dvr_title_search(search))>0)) AS hit
          FROM (SELECT t.title,dvr_fold(t.title) AS normal_title,i.search
                FROM (SELECT DISTINCT title FROM guide_airings) t CROSS JOIN input i)
        ),
        eligible AS (
          SELECT a.id,a.title,a.category,a.start_ms,t.normal_title
          FROM input i CROSS JOIN titles t CROSS JOIN guide_airings a ON a.title=t.title
          CROSS JOIN shown g ON g.id=a.guide_id
          WHERE t.hit=1 AND a.current=1 AND a.generation=g.generation
            AND a.end_ms>i.lo AND a.start_ms<i.hi AND a.end_ms>i.now
          UNION ALL
          SELECT a.id,a.title,a.category,a.start_ms,t.normal_title
          FROM input i CROSS JOIN matched_guides m CROSS JOIN shown g ON g.source_id=m.source_id AND g.guide_key=m.guide_key
          CROSS JOIN guide_airings a ON a.guide_id=g.id CROSS JOIN titles t ON t.title=a.title
          WHERE t.hit=0 AND a.current=1 AND a.generation=g.generation
            AND a.end_ms>i.lo AND a.start_ms<i.hi AND a.end_ms>i.now
        )
        """;

    internal FindPage<GuideChannel> Guide(IQueryCollection query, string actor) => store.Db.Read(() =>
    {
        if (string.IsNullOrWhiteSpace(actor)) throw new FindException(401,"favorite-auth-required");
        var scope = Optional(query,"scope") ?? "all";
        if (scope is not ("all" or "favorites")) throw Invalid("find-scope-invalid");
        var listings = Optional(query,"listings") ?? "with";
        if (listings is not ("with" or "all")) throw Invalid("guide-listings-invalid");
        var target = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { actor, scope, listings })));
        var revision = store.Db.Scalar<string>("SELECT CAST(COALESCE(SUM(version),0) AS TEXT) FROM guide_favorites WHERE user_id=?", actor) ?? "0";
        var context = Context(query, "guide", target, 20, 20, revision);
        // The order of the provider's channel numbers, then by name. The last channel shown says where the next page starts.
        const string Page = """
            SELECT * FROM listed l CROSS JOIN (SELECT ? AS last_id,? AS scope,? AS needs_shows,? AS lo,? AS hi,? AS now) i
            WHERE (i.scope='all' OR l.is_favorite=1) AND l.hit=1
              AND (i.last_id='' OR (l.sort_number,l.sort_name,l.id)>(SELECT sort_number,sort_name,id FROM listed WHERE id=i.last_id))
              AND (i.needs_shows=0 OR EXISTS (SELECT 1 FROM guide_airings a WHERE a.guide_id=l.guide_id AND a.current=1 AND a.generation=l.generation
                AND a.end_ms>i.lo AND a.start_ms<i.hi AND a.end_ms>i.now))
            ORDER BY l.sort_number,l.sort_name,l.id LIMIT ?
            """;
        var rows = store.Db.Query("""
            WITH members AS (
              SELECT COALESCE(g.id,'standalone-'||c.id) AS id, (g.id IS NULL) AS standalone,
                     c.name,s.name AS source_name,g.id AS guide_id,s.catalog_generation AS generation,CAST(n.number AS REAL) AS number,
                     CASE WHEN c.enabled=1 AND (g.id IS NULL OR
                       (c.id=g.anchor_channel_id AND c.suggested_guide_key=g.guide_key)) THEN c.id END AS direct_feed_id
              FROM guide_eligible_channels c JOIN sources s ON s.id=c.source_id
              LEFT JOIN channel_numbers n ON n.channel_id=c.id
              LEFT JOIN source_guides g ON g.source_id=s.id AND g.guide_key=c.guide_key
                 AND g.generation=s.catalog_generation AND c.guide_override_state<>'cleared'
              WHERE s.enabled=1 AND c.catalog_state='active' AND c.last_seen_generation=s.catalog_generation
            ), listed AS MATERIALIZED (
              SELECT m.id,MIN(m.name) AS name,m.source_name,COUNT(*) AS variants,m.standalone,MIN(m.direct_feed_id) AS direct_feed_id,m.guide_id,m.generation,
                     COALESCE(f.is_favorite,0) AS is_favorite,COALESCE(f.version,0) AS favorite_version,
                     COALESCE(MIN(CASE WHEN m.number>0 THEN m.number END),1e9) AS sort_number,dvr_fold(MIN(m.name)) AS sort_name,
                     (?='' OR MAX(INSTR(dvr_fold(m.name),?))>0) AS hit
              FROM members m LEFT JOIN guide_favorites f ON f.guide_id=m.guide_id AND f.user_id=?
              GROUP BY m.id
            )

            """ + Page, context.Search, context.Search, actor, context.Cursor?.LastText ?? "", scope, listings == "with" ? 1 : 0,
            context.From, context.To, context.Now, context.Limit + 1);
        var selected = rows.Take(context.Limit).ToArray();
        // The time grid asks for more programmes per row than the list view's three.
        var perChannelRaw = Optional(query,"perChannel");
        var perChannel = 3;
        if (perChannelRaw is not null && (!int.TryParse(perChannelRaw,NumberStyles.None,CultureInfo.InvariantCulture,out perChannel) || perChannel<1 || perChannel>24))
            throw Invalid("guide-per-channel-invalid");
        var items = selected.Select(row =>
        {
            var programmes = store.Db.Query("""
                SELECT a.* FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id
                JOIN sources s ON s.id=g.source_id WHERE g.id=? AND a.current=1
                  AND a.generation=s.catalog_generation AND a.end_ms>? AND a.start_ms<? AND a.end_ms>?
                ORDER BY a.start_ms,a.id LIMIT ?
                """, row["id"], context.From, context.To, context.Now, perChannel);
            var airings = programmes.Select(a => new FindAiring(Text(a,"id"),Text(a,"title"),Number(a,"start_ms"),Number(a,"end_ms"),
                Text(a,"identity")=="verified",Number(row,"variants"),Text(row,"source_name"),
                a["subtitle"] as string,a["description"] as string,a["season_number"] as long?,a["episode_number"] as long?,
                a["original_air_date"] as string,a["is_new"] is long n ? n==1 : null,a["is_repeat"] is long r ? r==1 : null)).ToArray();
            var guideId = Text(row,"id");
            var standalone = row.TryGetValue("standalone", out var separate) && separate is 1L;
            string? directFeed = null;
            if (listings == "all" && row.TryGetValue("direct_feed_id", out var anchor) && airings.Length == 0)
                directFeed = (standalone ? null : GuideMasterService.Preferred(store,guideId)) ?? anchor as string;
            // No listings: offer fixed blocks instead. They become guide entries when one is picked.
            if (directFeed is not null && store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM guide_airings WHERE guide_id=? AND current=1 AND end_ms>?)",guideId,context.Now) == 0)
            {
                var title = TimeBlocks.Title(Text(row,"name"));
                airings = TimeBlocks.Between(Math.Max(context.From,context.Now),Math.Min(context.To,context.Now+(long)TimeBlocks.Ahead.TotalMilliseconds)).Take(perChannel)
                    .Select(b => new FindAiring(TimeBlocks.DisplayId(directFeed,b.StartMs),title,b.StartMs,b.EndMs,false,1,Text(row,"source_name"),TimeBlock:true)).ToArray();
            }
            return new GuideChannel(guideId,Text(row,"name"),Text(row,"source_name"),Number(row,"variants"),airings,Number(row,"is_favorite")==1,Number(row,"favorite_version"), standalone,directFeed);
        }).ToArray();
        var next = rows.Count > context.Limit ? Encode(context,0,Text(selected[^1],"id"),"") : null;
        return new FindPage<GuideChannel>(items,next,context.Window,context.Version);
    });

    internal FindPage<FindGroup> Groups(IQueryCollection query) => store.Db.Read(() =>
    {
        var context = Context(query, "groups", "", 20, 50);
        var cursor = context.Cursor;
        // Keep cursors independent of display-title length/JSON escaping. The
        // representative canonical ID resolves the exact SQL sort key inside
        // this same generation/snapshot, without truncating or hashing titles.
        var previous = cursor is null ? null : store.Db.Query(
            "SELECT dvr_fold(title) AS normal_title,category FROM guide_airings WHERE id=? LIMIT 1",cursor.LastText).SingleOrDefault()
            ?? throw Invalid("find-cursor-invalid");
        if (previous is not null && Text(previous,"category")!=cursor!.LastCategory) throw Invalid("find-cursor-invalid");
        var rows = store.Db.Query(Search + """
            , grouped AS (
              SELECT MIN(id) AS id,MIN(title) AS title,normal_title,category,
                     MIN(start_ms) AS first_start,COUNT(*) AS airing_count
              FROM eligible GROUP BY normal_title,category
            )
            SELECT * FROM grouped
            WHERE ?=0 OR (first_start,normal_title,category)>(?,?,?)
            ORDER BY first_start,normal_title,category LIMIT ?
            """, context.From, context.To, context.Now, context.Search,
            cursor is null ? 0 : 1, cursor?.LastTime ?? 0, previous is null ? "" : Text(previous,"normal_title"), cursor?.LastCategory ?? "", context.Limit + 1);
        var selected = rows.Take(context.Limit).ToArray();
        var items = selected.Select(row => new FindGroup(Text(row,"id"), Text(row,"title"), Text(row,"category"), Number(row,"first_start"), Number(row,"airing_count"))).ToArray();
        string? next = null;
        if (rows.Count > context.Limit)
        {
            var last = selected[^1];
            next = Encode(context, Number(last,"first_start"), Text(last,"id"), Text(last,"category"));
        }
        return new FindPage<FindGroup>(items, next, context.Window, context.Version);
    });

    internal FindPage<FindAiring> GuideProgrammes(string groupId, IQueryCollection query) => store.Db.Read(() =>
    {
        var context = Context(query, "guide-airings", groupId, 10, 25);
        ValidateId(groupId);
        var cursor = context.Cursor;
        var rows = store.Db.Query(Eligible + """
            SELECT e.*,
              (SELECT COUNT(*) FROM guide_eligible_channels c
               WHERE c.source_id=e.source_id AND c.guide_key=e.guide_key
                 AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
                 AND c.last_seen_generation=(SELECT catalog_generation FROM sources WHERE id=e.source_id)) AS feed_count
            FROM eligible e
            WHERE guide_id=?
              AND (?=0 OR (start_ms,id)>(?,?))
            ORDER BY start_ms,id LIMIT ?
            """, context.From, context.To, context.Now, context.Search,
            groupId, cursor is null ? 0 : 1,
            cursor?.LastTime ?? 0, cursor?.LastText ?? "", context.Limit + 1);
        var selected = rows.Take(context.Limit).ToArray();
        var items = selected.Select(row => new FindAiring(Text(row,"id"),Text(row,"title"),Number(row,"start_ms"),Number(row,"end_ms"),Text(row,"identity")=="verified",Number(row,"feed_count"),Text(row,"source_name"),
            row["subtitle"] as string, row["description"] as string,
            row["season_number"] is long season ? season : null,
            row["episode_number"] is long episode ? episode : null,
            row["original_air_date"] as string,
            row["is_new"] is long isNew ? isNew == 1 : null,
            row["is_repeat"] is long isRepeat ? isRepeat == 1 : null)).ToArray();
        var next = rows.Count > context.Limit ? Encode(context, Number(selected[^1],"start_ms"),Text(selected[^1],"id"),"") : null;
        return new FindPage<FindAiring>(items,next,context.Window,context.Version);
    });

    internal FindPage<FindAiring> Airings(string groupId, IQueryCollection query, string? airingId = null) => store.Db.Read(() =>
    {
        var context = Context(query, "airings", groupId, 10, 25);
        ValidateId(groupId);
        if (airingId is not null)
        {
            ValidateId(airingId);
            if (context.Cursor is not null) throw Invalid("find-cursor-invalid");
        }
        // A representative may have become historical. Its display group still
        // resolves without treating its episode metadata as equivalence evidence.
        var target = store.Db.Query("SELECT dvr_fold(title) AS normal_title,category FROM guide_airings WHERE id=? LIMIT 1", groupId).SingleOrDefault()
            ?? throw new FindException(404,"find-group-not-found");
        var cursor = context.Cursor;
        var rows = store.Db.Query(Eligible + """
            SELECT e.*,
              (SELECT c.name FROM source_guides g JOIN guide_eligible_channels c ON c.id=g.anchor_channel_id
                WHERE g.id=e.guide_id AND c.catalog_state='active' AND c.guide_key=e.guide_key) AS station_name,
              (SELECT COUNT(*) FROM guide_eligible_channels c
               WHERE c.source_id=e.source_id AND c.guide_key=e.guide_key
                 AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
                 AND c.last_seen_generation=(SELECT catalog_generation FROM sources WHERE id=e.source_id)) AS feed_count
            FROM eligible e
            WHERE normal_title=? AND category=?
              AND (? IS NULL OR id=? COLLATE BINARY)
              AND (?=0 OR (start_ms,id)>(?,?))
            ORDER BY start_ms,id LIMIT ?
            """, context.From, context.To, context.Now, context.Search,
            target["normal_title"], target["category"], airingId, airingId, cursor is null ? 0 : 1,
            cursor?.LastTime ?? 0, cursor?.LastText ?? "", context.Limit + 1);
        if (airingId is not null && rows.Count == 0) throw new FindException(404,"find-airing-not-found");
        var selected = rows.Take(context.Limit).ToArray();
        var items = selected.Select(row => new FindAiring(Text(row,"id"),Text(row,"title"),Number(row,"start_ms"),Number(row,"end_ms"),Text(row,"identity")=="verified",Number(row,"feed_count"),Text(row,"source_name"),
            row["subtitle"] as string, row["description"] as string,
            row["season_number"] is long season ? season : null,
            row["episode_number"] is long episode ? episode : null,
            row["original_air_date"] as string,
            row["is_new"] is long isNew ? isNew == 1 : null,
            row["is_repeat"] is long isRepeat ? isRepeat == 1 : null, row["station_name"] as string)).ToArray();
        var next = rows.Count > context.Limit ? Encode(context, Number(selected[^1],"start_ms"),Text(selected[^1],"id"),"") : null;
        return new FindPage<FindAiring>(items,next,context.Window,context.Version);
    });

    internal FindFeedPage Feeds(string airingId, IQueryCollection query, string? feedId = null) => store.Db.Read(() =>
    {
        var context = Context(query,"feeds",airingId,3,20);
        ValidateId(airingId);
        if (feedId is not null)
        {
            ValidateId(feedId);
            if (context.Cursor is not null) throw Invalid("find-cursor-invalid");
        }
        var target = store.Db.Query(Eligible + " SELECT guide_id,source_id,guide_key,source_name FROM eligible WHERE id=? LIMIT 1",context.From,context.To,context.Now,context.Search,airingId).SingleOrDefault()
            ?? throw new FindException(404,"find-airing-not-found");
        var preferred = GuideMasterService.Preferred(store, Text(target,"guide_id"));
        // The first page promotes one safe default. Freeze that ID in the
        // continuation so later observations cannot move a row between pages.
        var recommended = context.Cursor is null
            ? FeedCaptureHistory.Primary(store,airingId)?["id"] as string
            : context.Cursor.LastCategory.Length > 0 ? context.Cursor.LastCategory : preferred;
        var total = store.Db.Scalar<long>("""
            SELECT COUNT(*) FROM guide_eligible_channels c JOIN sources s ON s.id=c.source_id
            WHERE c.source_id=? AND c.guide_key=? AND s.enabled=1
              AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
              AND c.last_seen_generation=s.catalog_generation
            """,target["source_id"],target["guide_key"]);
        // The scalar correlated presentation selector produces one row per
        // physical channel. Prefer its current primary name, then stable ID.
        var rows = store.Db.Query("""
            SELECT c.id,c.name,c.enabled,s.name AS source_name,
                   (c.guide_override_state='manual' AND c.suggested_guide_key IS NOT c.guide_key) AS guide_only,
                   p.group_title,p.language,p.advertised_quality
            FROM guide_eligible_channels c JOIN sources s ON s.id=c.source_id
            LEFT JOIN feed_presentations p ON p.id=(
              SELECT p2.id FROM feed_presentations p2
              WHERE p2.channel_id=c.id AND p2.source_id=c.source_id
                AND p2.generation=c.last_seen_generation
              ORDER BY CASE WHEN p2.name=c.name THEN 0 ELSE 1 END,p2.id LIMIT 1)
            WHERE c.source_id=? AND c.guide_key=? AND s.enabled=1
              AND c.catalog_state='active' AND c.guide_override_state<>'cleared'
              AND c.last_seen_generation=s.catalog_generation
              AND (? IS NULL OR c.id=? COLLATE BINARY)
              AND (?=0 OR (CASE WHEN c.id=? THEN 0 ELSE 1 END,c.id)>(CASE WHEN ?=? THEN 0 ELSE 1 END,?))
            ORDER BY CASE WHEN c.id=? THEN 0 ELSE 1 END,c.id LIMIT ?
            """,target["source_id"],target["guide_key"],feedId,feedId,context.Cursor is null ? 0 : 1,
                recommended,context.Cursor?.LastText,recommended,context.Cursor?.LastText ?? "",recommended,context.Limit+1);
        if (feedId is not null && rows.Count == 0) throw new FindException(404,"find-feed-not-found");
        var selected = rows.Take(context.Limit).ToArray();
        var items = selected.Select(row => new FindFeed(Text(row,"id"),Text(row,"name"),Text(row,"source_name"),row["group_title"] as string,row["language"] as string,row["advertised_quality"] as string,Number(row,"enabled")==1, Text(row,"id")==preferred, Number(row,"guide_only")==1, context.Cursor is null && Text(row,"id")==recommended)).ToArray();
        var next = rows.Count > context.Limit ? Encode(context,0,Text(selected[^1],"id"),recommended ?? "") : null;
        return new FindFeedPage(items,next,total,context.Window,context.Version);
    });

    private ReadContext Context(IQueryCollection query,string kind,string target,int defaultLimit,int maximumLimit,string? favoriteRevision = null)
    {
        // Parsing, generation comparison, scope resolution and queries all run
        // within the caller's single NativeSqlite transaction/database gate.
        var searchRaw = Optional(query,"search");
        if (searchRaw?.Length>120) throw Invalid("find-search-invalid");
        var search = FindFold.Normalize(searchRaw ?? "");
        var limitRaw = Optional(query,"limit");
        var limit = defaultLimit;
        if (limitRaw is not null && (!int.TryParse(limitRaw,NumberStyles.None,CultureInfo.InvariantCulture,out limit) || limit<1 || limit>maximumLimit)) throw Invalid("find-limit-invalid");
        var fromRaw = Optional(query,"fromUtcMs");
        var toRaw = Optional(query,"toUtcMs");
        var fromInput = ParseTime(fromRaw);
        var toInput = ParseTime(toRaw);
        var encoded = Optional(query,"cursor");
        var cursor = encoded is null ? null : Decode(encoded);
        var version = CatalogueVersion();
        if (favoriteRevision is not null)
            version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version + "|" + favoriteRevision)));
        if (cursor is not null && cursor.CatalogueVersion!=version) throw new FindException(409,"find-refresh-required");
        // Freeze eligibility as well as the requested window. Otherwise an
        // ongoing airing ending between pages changes a group's MIN(start_ms)
        // and can repeat that group or make its feed target disappear.
        var now = cursor?.ReadUtcMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var from = fromInput ?? cursor?.FromUtcMs ?? now;
        var toDecimal = toInput is not null ? (decimal)toInput.Value : cursor is not null ? cursor.ToUtcMs : (decimal)from+Week;
        if (toDecimal>MaximumTime || toDecimal<MinimumTime) throw Invalid("find-window-invalid");
        var to = (long)toDecimal;
        ValidateWindow(from,to);
        if (cursor is not null)
        {
            if (cursor.Kind!=kind || cursor.Target!=target || cursor.Search!=search || cursor.Limit!=limit || cursor.FromUtcMs!=from || cursor.ToUtcMs!=to) throw Invalid("find-cursor-invalid");
            if (kind=="groups")
            {
                ValidateCursorId(cursor.LastText);
                if (cursor.LastTime>=to || cursor.LastCategory.Length is <1 or >32) throw Invalid("find-cursor-invalid");
            }
            else
            {
                ValidateCursorId(cursor.LastText);
                if (cursor.LastCategory!="" && (kind!="feeds" || !ValidId(cursor.LastCategory)) || (kind is "feeds" or "guide") && cursor.LastTime!=0 || (kind is "airings" or "guide-airings") && cursor.LastTime>=to) throw Invalid("find-cursor-invalid");
            }
        }
        return new ReadContext(kind,target,search,limit,from,to,now,version,cursor);
    }

    internal string CatalogueVersion()
    {
        if (!store.Db.IsInTransaction) throw new InvalidOperationException("catalog-transaction-required");
        // Counts and monotonic version/generation sums avoid loading catalogue
        // rows. Mapping and enablement PATCHes increment channels.version;
        // source changes/imports increment sources.version. Session renewal is
        // intentionally absent. Hashing here protects no credential or identity.
        var row = store.Db.Query("""
            SELECT
              (SELECT COUNT(*) FROM sources) AS sc,
              (SELECT COALESCE(TOTAL(version),0) FROM sources) AS sv,
              (SELECT COALESCE(TOTAL(enabled),0) FROM sources) AS se,
              (SELECT COALESCE(TOTAL(catalog_generation),0) FROM sources) AS sg,
              (SELECT COUNT(*) FROM channels) AS cc,
              (SELECT COALESCE(TOTAL(version),0) FROM channels) AS cv,
              (SELECT COALESCE(TOTAL(enabled),0) FROM channels) AS ce,
              (SELECT COALESCE(TOTAL(last_seen_generation),0) FROM channels) AS cg,
              (SELECT COUNT(*) FROM channels WHERE catalog_state='active') AS ca
            """).Single();
        var value = string.Join("|",new[]{"sc","sv","se","sg","cc","cv","ce","cg","ca"}.Select(key=>Convert.ToString(row[key],CultureInfo.InvariantCulture)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static string? Optional(IQueryCollection query,string key)
    {
        if (!query.TryGetValue(key,out var values)) return null;
        if (values.Count!=1 || values[0] is null) throw Invalid("find-query-invalid");
        return values[0]!;
    }

    private static long? ParseTime(string? raw)
    {
        if (raw is null) return null;
        if (!long.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out var value) || value<0 || value>MaximumTime) throw Invalid("find-window-invalid");
        return value;
    }

    private static void ValidateWindow(long from,long to)
    {
        if (from<MinimumTime || from>MaximumTime || to<MinimumTime || to>MaximumTime || to<=from || (decimal)to-from>Week) throw Invalid("find-window-invalid");
    }

    private static void ValidateId(string id)
    {
        if (!ValidId(id)) throw new FindException(404,"find-target-not-found");
    }
    private static bool ValidId(string? id) => id is {Length: >0 and <=128} && id.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static void ValidateCursorId(string id) { if (!ValidId(id)) throw Invalid("find-cursor-invalid"); }
    private static FindException Invalid(string code) => new(422,code);
    private static string Text(IReadOnlyDictionary<string,object?> row,string key) => (string)row[key]!;
    private static long Number(IReadOnlyDictionary<string,object?> row,string key) => (long)row[key]!;

    private static string Encode(ReadContext context,long time,string text,string category)
    {
        var payload = new Cursor(1,context.Kind,context.Target,context.Search,context.Limit,context.From,context.To,context.Version,time,text,category,context.Now);
        return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload,CursorJson)).TrimEnd('=').Replace('+','-').Replace('/','_');
    }

    private static Cursor Decode(string encoded)
    {
        if (encoded.Length is <1 or >8192 || encoded.Length%4==1 || encoded.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-' && c!='_')) throw Invalid("find-cursor-invalid");
        try
        {
            var padded = encoded.Replace('-','+').Replace('_','/');
            padded += new string('=',(4-padded.Length%4)%4);
            var bytes = Convert.FromBase64String(padded);
            using var document = JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=4});
            if (document.RootElement.ValueKind!=JsonValueKind.Object) throw Invalid("find-cursor-invalid");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!names.Add(property.Name)) throw Invalid("find-cursor-invalid");
            if (names.Count!=12) throw Invalid("find-cursor-invalid");
            var cursor = JsonSerializer.Deserialize<Cursor>(bytes,CursorJson) ?? throw Invalid("find-cursor-invalid");
            if (cursor.Protocol!=1 || cursor.Kind is not ("groups" or "airings" or "feeds" or "guide" or "guide-airings") || cursor.Target is null || cursor.Search is null || cursor.CatalogueVersion is null || cursor.LastText is null || cursor.LastCategory is null) throw Invalid("find-cursor-invalid");
            if (cursor.Kind=="groups" ? cursor.Target!="" : !ValidId(cursor.Target)) throw Invalid("find-cursor-invalid");
            var maximum = cursor.Kind=="groups" ? 50 : cursor.Kind is "airings" or "guide-airings" ? 25 : 20;
            if (cursor.Limit<1 || cursor.Limit>maximum || cursor.Search.Length>120 || cursor.Search!=FindFold.Normalize(cursor.Search) || cursor.LastText.Length>4096 || cursor.LastCategory.Length>4096 || cursor.CatalogueVersion.Length!=64 || cursor.CatalogueVersion.Any(c=>!char.IsAsciiHexDigit(c)) || cursor.LastTime<MinimumTime || cursor.LastTime>MaximumTime) throw Invalid("find-cursor-invalid");
            ValidateWindow(cursor.FromUtcMs,cursor.ToUtcMs);
            if (cursor.ReadUtcMs<0 || cursor.ReadUtcMs>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) throw Invalid("find-cursor-invalid");
            return cursor;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            throw Invalid("find-cursor-invalid");
        }
    }

    private sealed record Cursor(int Protocol,string Kind,string Target,string Search,int Limit,long FromUtcMs,long ToUtcMs,string CatalogueVersion,long LastTime,string LastText,string LastCategory,long ReadUtcMs);
    private sealed record ReadContext(string Kind,string Target,string Search,int Limit,long From,long To,long Now,string Version,Cursor? Cursor)
    {
        internal FindWindow Window => new(From,To);
    }
}
