namespace Dvr.Host;

// Without a channel the DVR picks the station that has the show most often.
internal sealed record FollowSeries(string AiringId, string? FeedId=null);
internal sealed record EditSubscription(string Mode,long ExpectedVersion,int PrePaddingSeconds,int PostPaddingSeconds,int KeepLast=0,bool NewOnly=false,bool Favourite=false);
internal sealed record SeriesSubscription(string Id,string Title,string FeedId,string FeedName,string Mode,long Version,int PrePaddingSeconds,int PostPaddingSeconds,
    string? OtherFeedId=null,string? OtherFeedName=null,long Booked=0,int KeepLast=0,bool NewOnly=false,bool Favourite=false);
internal sealed record SeriesMatch(string AiringId,string? Subtitle,long StartMs,long EndMs,bool Verified,string? EpisodeLabel,bool InPlex=false);

internal sealed class SeriesWatch(DvrStore store, RecordingReadinessService readiness, RecordingIntentService intents)
{
    internal static void Initialize(DvrStore store)
    {
        SeriesEpisodeNumbers.Initialize(store.Db);
        store.Db.Execute("""
        CREATE TABLE IF NOT EXISTS series_subscriptions(
          id TEXT PRIMARY KEY,owner_id TEXT NOT NULL,owner_version INTEGER NOT NULL,
          guide_id TEXT NOT NULL,channel_id TEXT NOT NULL,title TEXT NOT NULL,title_fold TEXT NOT NULL,
          mode TEXT NOT NULL CHECK(mode IN ('watch','auto','paused')),version INTEGER NOT NULL,
          pre_seconds INTEGER NOT NULL DEFAULT 0,post_seconds INTEGER NOT NULL DEFAULT 0,
          UNIQUE(owner_id,guide_id,channel_id,title_fold));
        -- Other stations a rule has used because its own no longer had the show. At most one is in use.
        CREATE TABLE IF NOT EXISTS series_stations(
          rule_id TEXT NOT NULL,guide_id TEXT NOT NULL,channel_id TEXT NOT NULL,in_use INTEGER NOT NULL,
          PRIMARY KEY(rule_id,guide_id,channel_id));
        """);
        // Rules from before extra time had a default were all made without any.
        if(store.Db.Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('series_subscriptions') WHERE name='keep_last'")==0)
            ExtraTime.DefaultChanged(store,(0,0),ExtraTime.Seconds(store));
        // 0 keeps everything.
        store.TryMigrate("ALTER TABLE series_subscriptions ADD COLUMN keep_last INTEGER NOT NULL DEFAULT 0");
        store.TryMigrate("ALTER TABLE series_subscriptions ADD COLUMN new_only INTEGER NOT NULL DEFAULT 0");
        store.TryMigrate("ALTER TABLE series_subscriptions ADD COLUMN favourite INTEGER NOT NULL DEFAULT 0");
        // Bookings a rule made. Only these give way to a favourite, never one made by hand.
        store.Db.Execute("CREATE TABLE IF NOT EXISTS series_bookings(job_id TEXT PRIMARY KEY,rule_id TEXT NOT NULL)");
        store.Db.Execute("CREATE INDEX IF NOT EXISTS programmes_episode ON programmes(episode_key) WHERE episode_key IS NOT NULL");
        store.Db.Execute("""
        DROP VIEW IF EXISTS series_effective;
        CREATE VIEW series_effective AS
          SELECT w.id,w.owner_id,w.owner_version,COALESCE(f.guide_id,w.guide_id) AS guide_id,COALESCE(f.channel_id,w.channel_id) AS channel_id,
            w.title,w.title_fold,w.mode,w.version,w.pre_seconds,w.post_seconds,w.new_only
          FROM series_subscriptions w LEFT JOIN series_stations f ON f.rule_id=w.id AND f.in_use=1;
        """);
    }

    private const string Columns = """
        SELECT w.*,COALESCE(c.name,'A channel that’s gone') AS feed_name,f.channel_id AS other_id,o.name AS other_name,
          (SELECT COUNT(*) FROM jobs j WHERE j.state IN ('scheduled','recording') AND dvr_fold(j.title)=w.title_fold) AS booked
        FROM series_subscriptions w LEFT JOIN channels c ON c.id=w.channel_id
        LEFT JOIN series_stations f ON f.rule_id=w.id AND f.in_use=1 LEFT JOIN channels o ON o.id=f.channel_id
        """;
    private static SeriesSubscription ToRule(IReadOnlyDictionary<string,object?> row) =>
        new((string)row["id"]!, (string)row["title"]!, (string)row["channel_id"]!, (string)row["feed_name"]!,
            (string)row["mode"]!, (long)row["version"]!,checked((int)(long)row["pre_seconds"]!),checked((int)(long)row["post_seconds"]!),
            row["other_id"] as string,row["other_name"] as string,(long)row["booked"]!,checked((int)(long)row["keep_last"]!),(long)row["new_only"]! == 1,(long)row["favourite"]! == 1);

    internal IReadOnlyList<SeriesSubscription> List(string owner) => store.Db.Query(Columns+" WHERE w.owner_id=? ORDER BY w.title,w.id",owner).Select(ToRule).ToArray();

    // Following a show records it from now on, like adding one in Sonarr does.
    internal SeriesSubscription Follow(string owner,FollowSeries request) => store.Db.Transaction(() =>
    {
        if(request.FeedId is null) request=Best(request.AiringId,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var row = store.Db.Query("""
            SELECT a.title,g.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN sources s ON s.id=g.source_id
            JOIN guide_eligible_channels c ON c.source_id=s.id AND c.guide_key=g.guide_key
            WHERE a.id=? AND c.id=? AND s.enabled=1 AND a.current=1 AND a.end_ms>? AND a.generation=s.catalog_generation
              AND g.generation=s.catalog_generation AND c.last_seen_generation=s.catalog_generation AND c.catalog_state='active'
              AND c.guide_override_state<>'cleared'
            """,request.AiringId,request.FeedId,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).SingleOrDefault()
            ?? throw new FindException(404,"series-selection-not-found");
        var title=(string)row["title"]!;
        var fold=FindFold.Normalize(title);
        store.Db.Execute("UPDATE channels SET enabled=1,version=version+1 WHERE id=? AND enabled=0",request.FeedId);
        var (before,after)=ExtraTime.Seconds(store);
        store.Db.Execute("""
            INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version,pre_seconds,post_seconds)
            SELECT ?,u.id,u.auth_version,?,?,?,?,'auto',1,?,? FROM users u WHERE u.id=?
            ON CONFLICT(owner_id,guide_id,channel_id,title_fold) DO UPDATE SET mode='auto',owner_version=excluded.owner_version,version=version+1 WHERE mode<>'auto'
            """,Guid.NewGuid().ToString("N"),row["id"],request.FeedId,title,fold,before,after,owner);
        return ToRule(store.Db.Query(Columns+" WHERE w.owner_id=? AND w.guide_id=? AND w.channel_id=? AND w.title_fold=?",
            owner,row["id"],request.FeedId,fold).Single());
    });

    // The station that lists the show most often; the one it was picked on wins a tie.
    private FollowSeries Best(string airing,long now)
    {
        var stations=store.Db.Query("""
            SELECT MIN(a.id) AS airing FROM guide_airings picked JOIN guide_airings a ON a.title=picked.title AND a.current=1 AND a.end_ms>?
            JOIN source_guides g ON g.id=a.guide_id JOIN sources s ON s.id=g.source_id AND s.enabled=1 AND s.catalog_generation=a.generation AND g.generation=a.generation
            WHERE picked.id=? GROUP BY a.guide_id ORDER BY COUNT(*) DESC,a.guide_id=picked.guide_id DESC,a.guide_id LIMIT 20
            """,now,airing);
        foreach(var station in stations)
            if(FeedCaptureHistory.Primary(store,(string)station["airing"]!) is { } feed) return new((string)station["airing"]!,(string)feed["id"]!);
        throw new FindException(404,"series-selection-not-found");
    }

    // Stops following. What was recorded stays; what is still booked goes only when the owner says so.
    internal object Remove(string owner,string id,bool cancelBooked) => store.Db.Transaction<object>(() =>
    {
        var fold=(string)Rule(owner,id)["title_fold"]!;
        var cancelled=0;
        if(cancelBooked)
            foreach(var job in store.Db.Query("SELECT id,recording_id FROM jobs WHERE state='scheduled' AND start_ms>? AND dvr_fold(title)=? AND NOT EXISTS(SELECT 1 FROM ingest_leases l WHERE l.job_id=jobs.id)",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),fold))
            {
                store.Db.Execute("UPDATE jobs SET state='cancelled',reason=?,version=version+1 WHERE id=?",RemovedReason,job["id"]);
                store.Db.Execute("UPDATE recordings SET status='cancelled',capture_phase='cancelled',finished_ms=?,version=version+1 WHERE id=?",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),job["recording_id"]);
                cancelled++;
            }
        store.Db.Execute("DELETE FROM series_stations WHERE rule_id=?",id);
        store.Db.Execute("DELETE FROM series_subscriptions WHERE id=?",id);
        return new {id,cancelled};
    });

    // Episodes cancelled because the whole show was dropped are wanted again when the show is.
    internal const string RemovedReason="series-removed";
    // Gave up its place to a favourite or to a show the owner chose over it, so it is wanted again too.
    internal const string GaveWayReason="gave-way-to-favourite";

    internal SeriesSubscription Edit(string owner,string id,EditSubscription request) => store.Db.Transaction(() =>
    {
        if(request.Mode is not ("watch" or "auto" or "paused") || request.KeepLast is <0 or >KeepLast.Most ||
            request.PrePaddingSeconds is <0 or >3600 || request.PostPaddingSeconds is <0 or >3600)
            throw new FindException(422,"series-settings-invalid");
        var existing=Rule(owner,id);
        if ((long)existing["version"]! != request.ExpectedVersion) throw new FindException(409,"series-subscription-changed");
        if (request.Mode=="auto") Settle(id,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (request.Mode=="auto" && store.Db.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM series_effective w JOIN guide_eligible_channels c ON c.id=w.channel_id
              JOIN source_guides g ON g.id=w.guide_id AND g.guide_key=c.guide_key AND g.source_id=c.source_id
              JOIN sources s ON s.id=g.source_id WHERE w.id=? AND c.enabled=1 AND s.enabled=1 AND c.catalog_state='active'
                AND g.generation=s.catalog_generation AND c.last_seen_generation=s.catalog_generation AND c.guide_override_state<>'cleared'
                AND (c.guide_override_state='provider' OR c.suggested_guide_key=c.guide_key))
            """,id)!=1) throw new FindException(409,"series-feed-unavailable");
        var changed=store.Db.Execute("""
            UPDATE series_subscriptions SET mode=?,pre_seconds=?,post_seconds=?,keep_last=?,new_only=?,favourite=?,owner_version=(SELECT auth_version FROM users WHERE id=?),version=version+1
            WHERE id=? AND owner_id=? AND version=?
            """,request.Mode,request.PrePaddingSeconds,request.PostPaddingSeconds,request.KeepLast,request.NewOnly,request.Favourite,owner,id,owner,request.ExpectedVersion);
        if(changed!=1) throw new FindException(409,"series-subscription-changed");
        return ToRule(Rule(owner,id));
    });

    private IReadOnlyDictionary<string,object?> Rule(string owner,string id) =>
        store.Db.Query(Columns+" WHERE w.owner_id=? AND w.id=?",owner,id).SingleOrDefault() ?? throw new FindException(404,"series-subscription-not-found");

    // A rule belongs to the station it was made on. When that station is gone or lists no more of the show, the rule
    // borrows one other station that does, and goes back as soon as its own has the show again.
    // A weekly show is often missing from the few days a guide covers, which doesn't mean the station dropped it. So for the
    // first days only a station that has the show over and over counts, never one that just repeats this week's episode.
    internal const long QuietMs = 8L*86_400_000;
    internal const int OftenAirings = 3;
    private readonly Dictionary<string,string> searched = new(StringComparer.Ordinal);

    private void Settle(string id,long now)
    {
        var rule=store.Db.Query("SELECT guide_id,channel_id,title_fold FROM series_subscriptions WHERE id=?",id).Single();
        var fold=(string)rule["title_fold"]!;
        bool Usable(object? guide,object? channel)=>store.Db.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM guide_eligible_channels c JOIN source_guides g ON g.source_id=c.source_id AND g.guide_key=c.guide_key
              JOIN sources s ON s.id=g.source_id WHERE g.id=? AND c.id=? AND c.enabled=1 AND s.enabled=1 AND c.catalog_state='active'
                AND g.generation=s.catalog_generation AND c.last_seen_generation=s.catalog_generation AND c.guide_override_state<>'cleared'
                AND (c.guide_override_state='provider' OR c.suggested_guide_key=c.guide_key))
            """,guide,channel)==1;
        bool Upcoming(object? guide)=>store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM guide_airings a WHERE a.guide_id=? AND a.current=1 AND a.end_ms>? AND dvr_fold(a.title)=?)",guide,now,fold)==1;

        var usable=Usable(rule["guide_id"],rule["channel_id"]);
        if(usable && Upcoming(rule["guide_id"]))
        {
            store.Db.Execute("UPDATE series_stations SET in_use=0 WHERE rule_id=? AND in_use=1",id);
            return;
        }
        var recent=usable && store.Db.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM guide_airings a WHERE a.guide_id=? AND a.end_ms>? AND a.end_ms<=? AND dvr_fold(a.title)=?)
            """,rule["guide_id"],now-QuietMs,now,fold)==1;
        var other=store.Db.Query("SELECT guide_id,channel_id FROM series_stations WHERE rule_id=? AND in_use=1",id).SingleOrDefault();
        if(other is not null && Usable(other["guide_id"],other["channel_id"]) && Upcoming(other["guide_id"])) return;
        // Looking through the whole guide is slow, so it's only done again after the guide or the channels changed.
        var state=store.Db.Scalar<string>("""
            SELECT COALESCE((SELECT GROUP_CONCAT(id||':'||enabled||':'||catalog_generation) FROM sources),'')||'/'||(SELECT COUNT(*) FROM channels WHERE enabled=1)
            """)!+(recent ? "/recent" : "");
        lock(searched) { if(searched.TryGetValue(id,out var last) && last==state) return; searched[id]=state; }
        foreach(var station in store.Db.Query("""
            SELECT g.id,MIN(a.id) AS airing FROM sources s JOIN source_guides g ON g.source_id=s.id AND g.generation=s.catalog_generation
            JOIN guide_airings a ON a.guide_id=g.id AND a.current=1 AND a.end_ms>? AND a.generation=s.catalog_generation
            WHERE s.enabled=1 AND dvr_fold(a.title)=? GROUP BY g.id HAVING COUNT(*)>=? ORDER BY COUNT(*) DESC,g.id LIMIT 50
            """,now,fold,recent ? OftenAirings : 1))
        {
            if(FeedCaptureHistory.Primary(store,(string)station["airing"]!) is not { } feed || !Usable(station["id"],feed["id"])) continue;
            store.Db.Execute("UPDATE series_stations SET in_use=0 WHERE rule_id=? AND in_use=1",id);
            store.Db.Execute("INSERT INTO series_stations(rule_id,guide_id,channel_id,in_use) VALUES(?,?,?,1) ON CONFLICT DO UPDATE SET in_use=1",id,station["id"],feed["id"]);
            return;
        }
    }

    private const string Matching = """
        FROM series_effective w JOIN guide_eligible_channels c ON c.id=w.channel_id
        JOIN source_guides g ON g.id=w.guide_id AND g.guide_key=c.guide_key AND g.source_id=c.source_id
        JOIN sources s ON s.id=g.source_id JOIN guide_airings a ON a.guide_id=g.id
        LEFT JOIN series_airing_numbers n ON n.airing_id=a.id
        WHERE w.id=? AND a.current=1 AND s.enabled=1 AND c.catalog_state='active'
          AND c.guide_override_state<>'cleared' AND c.last_seen_generation=s.catalog_generation
          AND a.generation=s.catalog_generation AND g.generation=s.catalog_generation
          AND a.end_ms>? AND dvr_fold(a.title)=w.title_fold
        """;

    // Two distinct official IDs can share a number (e.g. specials). Only exact selection or
    // an official ID is conclusive in that case, even when one original airing has expired.
    private const string Identified = """
        ((a.identity='verified' AND a.episode_key IS NOT NULL) OR n.number IS NULL OR NOT EXISTS(
            SELECT COUNT(DISTINCT v.episode_key) FROM guide_airings v JOIN series_airing_numbers vn ON vn.airing_id=v.id
            WHERE v.guide_id=w.guide_id AND (vn.number=n.number OR vn.booked_number=n.number)
              AND v.episode_key IS NOT NULL AND v.identity='verified' AND dvr_fold(v.title)=w.title_fold
            HAVING COUNT(DISTINCT v.episode_key)>1))
        """;
    // An airing the guide gives no number (court shows, talk shows, a missing detail) is eligible once,
    // deduplicated by airing ID. A recording too many is better than a show that never records.
    internal IReadOnlyList<SeriesMatch> Matches(string owner,string id,long after,string afterId) => store.Db.Transaction(() =>
    {
        Rule(owner,id);
        Settle(id,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        const string columns = """
            SELECT a.id,a.subtitle,a.start_ms,a.end_ms,
                CASE WHEN n.number IS NOT NULL THEN printf('S%d E%d',n.number/1000,n.number%1000) END AS episode_label,
            """ + " NOT (" + PlexEpisodeIndex.NotInPlex + ") AS in_plex, ";
        return store.Db.Query(columns+Identified+" AS identified "+Matching+
            " AND (a.start_ms,a.id)>(?,?) ORDER BY a.start_ms,a.id LIMIT 21",id,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),after,afterId)
            .Select(r=>new SeriesMatch((string)r["id"]!,r["subtitle"] as string,(long)r["start_ms"]!,(long)r["end_ms"]!,
                (long)r["identified"]! == 1,r["episode_label"] as string,(long)r["in_plex"]! == 1)).ToArray();
    });

    // An episode counts as recorded, or booked, on whatever channel that was. A recording with something wrong with it doesn't.
    // Shows without any episode number are never matched here.
    private const string GoodJob = """
        dvr_fold(q.title)=w.title_fold AND k.state IN ('scheduled','recording','finalizing','complete')
          AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=k.recording_id AND v.reason<>'reviewed-ok')
          AND NOT EXISTS(SELECT 1 FROM recording_checks x WHERE x.recording_id=k.recording_id AND x.code IS NOT NULL AND x.dismissed=0)
        """;
    private const string NotRecorded = "NOT EXISTS(SELECT 1 FROM programmes q JOIN jobs k ON k.programme_id=q.id WHERE a.identity='verified' AND q.episode_key=a.episode_key AND q.identity='verified' AND " + GoodJob + """
        ) AND NOT EXISTS(SELECT 1 FROM series_airing_numbers qn JOIN programmes q ON q.airing_id=qn.airing_id JOIN jobs k ON k.programme_id=q.id
          WHERE qn.booked_number=n.number AND (q.episode_key IS NULL OR a.episode_key IS NULL) AND
        """ + " " + GoodJob + ")";

    private const string Eligible = """
          AND w.mode='auto' AND c.enabled=1 AND (c.guide_override_state='provider' OR c.suggested_guide_key=c.guide_key)
          AND
        """ + " " + Identified + " " + """
          AND a.start_ms-w.pre_seconds*1000>?
          AND (w.new_only=0 OR a.is_new=1 OR (a.is_repeat IS NOT 1 AND (a.original_air_date IS NULL OR a.original_air_date>=date(a.start_ms/1000-7*86400,'unixepoch'))))
        """ + " AND " + PlexEpisodeIndex.NotInPlex + " AND " + NotRecorded + " " + """
          AND EXISTS(SELECT 1 FROM users u WHERE u.id=w.owner_id AND u.auth_version=w.owner_version)
          AND NOT EXISTS(SELECT 1 FROM jobs j JOIN programmes p ON p.id=j.programme_id
            LEFT JOIN guide_airings prior ON prior.id=p.airing_id
            LEFT JOIN series_airing_numbers prior_number ON prior_number.airing_id=prior.id
            WHERE NOT (j.state='cancelled' AND COALESCE(j.reason,'') IN ('series-removed','gave-way-to-favourite'))
              AND (j.channel_id IN (SELECT x.id FROM guide_eligible_channels x WHERE x.source_id=c.source_id AND x.guide_key=c.guide_key)
                OR j.channel_id IN (SELECT r.channel_id FROM series_subscriptions r WHERE r.id=w.id UNION ALL SELECT t.channel_id FROM series_stations t WHERE t.rule_id=w.id))
              AND (p.airing_id=a.id OR (dvr_fold(p.title)=w.title_fold AND
              ((p.episode_key=a.episode_key AND p.identity='verified') OR
                ((p.episode_key IS NULL OR a.episode_key IS NULL) AND (prior.guide_id=w.guide_id OR prior.guide_id IN
                  (SELECT r.guide_id FROM series_subscriptions r WHERE r.id=w.id UNION ALL SELECT t.guide_id FROM series_stations t WHERE t.rule_id=w.id)) AND prior_number.booked_number=n.number))
              AND j.state IN ('scheduled','recording','finalizing','partial','complete','cancelled'))))
        """;

    // Learned extra time stops where the next show we follow begins, so it can't push that one out.
    internal static int PostPadding(DvrStore store,string airing,long endMs,int own,int learned)
    {
        if(learned<=own) return own;
        var next=store.Db.Scalar<long?>("""
            SELECT MIN(a.start_ms-w.pre_seconds*1000) FROM series_effective w
            JOIN guide_airings a ON a.guide_id=w.guide_id AND a.current=1 AND dvr_fold(a.title)=w.title_fold
            LEFT JOIN series_airing_numbers n ON n.airing_id=a.id
            WHERE w.mode='auto' AND a.id<>? AND a.start_ms>=? AND a.start_ms-w.pre_seconds*1000<? AND
            """+" "+PlexEpisodeIndex.NotInPlex,airing,endMs,endMs+learned*1000L);
        return next is null ? learned : (int)Math.Clamp((next.Value-endMs)/1000,own,learned);
    }

    internal async Task CheckAsync(string owner,string id,CancellationToken ct)
    {
        if((string)Rule(owner,id)["mode"]!!="auto") return;
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rule=store.Db.Transaction(()=>{ Settle(id,now); return ToRule(Rule(owner,id)); });
        if(rule.Mode!="auto") return;
        var feed=rule.OtherFeedId ?? rule.FeedId;
        IEnumerable<IReadOnlyDictionary<string,object?>> Wanted(bool clashing)=>store.Db.Query("SELECT a.id,a.start_ms,a.end_ms,a.episode_key,n.number "+Matching+Eligible+" ORDER BY a.start_ms,a.id",id,now,now)
            .Where(r=>(ExtraTime.Fit(store.Db,rule.Title,(long)r["start_ms"]!-rule.PrePaddingSeconds*1000L,(long)r["end_ms"]!+rule.PostPaddingSeconds*1000L,(long)r["start_ms"]!,(long)r["end_ms"]!).Refused is null)!=clashing)
            .Take(32).ToArray();
        // This callback runs under the same transaction that publishes the ordinary recording intent.
        // It prevents a concurrent pause, a changed episode ID or another booking from winning the race.
        bool StillConsented(IReadOnlyDictionary<string,object?> row)
        {
            var instant=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 "+Matching+Eligible+
                " AND w.owner_id=? AND w.version=? AND w.channel_id=? AND a.id=? AND a.episode_key IS ? AND n.number IS ?)",id,instant,instant,owner,rule.Version,feed,row["id"],row["episode_key"],row["number"])==1;
        }
        async Task<bool> Commit(RecordingIntentRequest request,Func<bool> consented)
        {
            await intents.CommitSubscriptionAsync(owner,request,consented,ct);
            if(store.Db.Scalar<string>("SELECT job_id FROM recording_intents WHERE user_id=? AND client_key=? AND state='committed'",owner,request.ClientIntentKey) is not { } job) return false;
            store.Db.Execute("INSERT INTO series_bookings(job_id,rule_id) VALUES(?,?) ON CONFLICT(job_id) DO UPDATE SET rule_id=excluded.rule_id",job,id);
            return true;
        }
        // Books a favourite's own showing in the place of another show.
        async Task<bool> Instead(IReadOnlyDictionary<string,object?> row,bool onlyWhenShownLater)
        {
            if(MakeWay(rule,row,now,onlyWhenShownLater) is not { } moved) return false;
            var booked=false;
            try
            {
                var review=readiness.Review(new RecordingReadinessRequest((string)row["id"]!,feed,rule.PrePaddingSeconds,rule.PostPaddingSeconds,false,true,false),ct);
                if(review.ConfirmationAllowed && !review.ActivationRequired && !review.LateStart)
                    booked=await Commit(new RecordingIntentRequest(Guid.NewGuid().ToString("D"),(string)row["id"]!,feed,review.CatalogueVersion,review.SettingsVersion,
                        false,true,false,rule.PrePaddingSeconds,rule.PostPaddingSeconds),()=>StillConsented(row));
            }
            catch(RecordingReadinessException) { }
            finally { if(!booked) store.Db.Transaction(()=>GiveBack(moved)); }
            return booked;
        }
        var rows=Wanted(clashing:false);
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var airing=(string)row["id"]!;
            // Shows that have run late before get the learned extra time at the end.
            var post=PostPadding(store,airing,(long)row["end_ms"]!,rule.PostPaddingSeconds,SmartPadding.Suggest(store,rule.Title).Seconds);
            RecordingReadinessDto Review(int seconds)=>readiness.Review(
                new RecordingReadinessRequest(airing,feed,rule.PrePaddingSeconds,seconds,false,true,false),ct);
            RecordingReadinessDto review;
            try
            {
                review=Review(post);
                // The extra time is a bonus. If it's what stops the booking, record without it.
                if(!review.ConfirmationAllowed && post>rule.PostPaddingSeconds) review=Review(post=rule.PostPaddingSeconds);
            }
            catch(RecordingReadinessException) {continue;}
            if(!review.ConfirmationAllowed || review.ActivationRequired || review.LateStart) continue;
            var request=new RecordingIntentRequest(Guid.NewGuid().ToString("D"),airing,feed,review.CatalogueVersion,review.SettingsVersion,
                false,true,false,rule.PrePaddingSeconds,post);
            await Commit(request,()=>StillConsented(row));
        }
        // What is still wanted but clashes: another showing of the same episode that fits, on any station. Without one it
        // stays for a later check, when there may be room.
        foreach(var row in Wanted(clashing:true))
        {
            ct.ThrowIfCancellationRequested();
            // A favourite takes the place of a show that is on again later. Failing that, it waits for its own later showing,
            // and only when it has none does the other show lose out.
            if(rule.Favourite && await Instead(row,onlyWhenShownLater:true)) continue;
            if(ClashFixer.Find(store,(string)row["id"]!,rule.PrePaddingSeconds,rule.PostPaddingSeconds,now).FirstOrDefault() is not { } other)
            {
                if(rule.Favourite) await Instead(row,onlyWhenShownLater:false);
                continue;
            }
            RecordingReadinessDto review;
            try { review=readiness.Review(new RecordingReadinessRequest(other.AiringId,other.FeedId,rule.PrePaddingSeconds,rule.PostPaddingSeconds,false,true,false),ct); }
            catch(RecordingReadinessException) {continue;}
            if(!review.ConfirmationAllowed || review.ActivationRequired || review.LateStart) continue;
            await Commit(new RecordingIntentRequest(Guid.NewGuid().ToString("D"),other.AiringId,other.FeedId,review.CatalogueVersion,review.SettingsVersion,
                false,true,false,rule.PrePaddingSeconds,rule.PostPaddingSeconds),()=>
            {
                if(!StillConsented(row)) return false;
                // From now on this station counts as one of the rule's, so the same episode isn't booked a second time.
                store.Db.Execute("INSERT OR IGNORE INTO series_stations(rule_id,guide_id,channel_id,in_use) VALUES(?,?,?,0)",id,other.GuideId,other.FeedId);
                return true;
            });
        }
    }

    // Takes one show that isn't a favourite out of the schedule when that is enough to make the favourite fit. Returns what was taken out.
    private string? MakeWay(SeriesSubscription rule,IReadOnlyDictionary<string,object?> row,long now,bool onlyWhenShownLater) => store.Db.Transaction(() =>
    {
        long start=(long)row["start_ms"]!,end=(long)row["end_ms"]!;
        foreach(var other in store.Db.Query("""
            SELECT j.id,p.airing_id,w.pre_seconds,w.post_seconds FROM series_bookings b JOIN jobs j ON j.id=b.job_id JOIN programmes p ON p.id=j.programme_id
            JOIN series_subscriptions w ON w.id=b.rule_id
            WHERE w.favourite=0 AND j.state='scheduled' AND j.start_ms>? AND j.start_ms<? AND j.end_ms>? AND NOT EXISTS(SELECT 1 FROM ingest_leases l WHERE l.job_id=j.id)
            ORDER BY j.start_ms,j.id
            """,now+600_000,end,start))
        {
            var job=(string)other["id"]!;
            TakeOut(store,job);
            if(ExtraTime.Fit(store.Db,rule.Title,start-rule.PrePaddingSeconds*1000L,end+rule.PostPaddingSeconds*1000L,start,end).Refused is null &&
                (!onlyWhenShownLater || other["airing_id"] is string airing &&
                    ClashFixer.Find(store,airing,checked((int)(long)other["pre_seconds"]!),checked((int)(long)other["post_seconds"]!),now).Count>0)) return job;
            GiveBack(job);
        }
        return null;
    });

    // Also when the owner chose another show over it. A followed series then finds its own later showing.
    internal static void TakeOut(DvrStore store,string job)
    {
        store.Db.Execute("UPDATE jobs SET state='cancelled',reason=?,version=version+1 WHERE id=?",GaveWayReason,job);
        store.Db.Execute("UPDATE recordings SET status='cancelled',capture_phase='cancelled',finished_ms=?,version=version+1 WHERE job_id=?",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),job);
    }

    private void GiveBack(string job)
    {
        if(store.Db.Execute("UPDATE jobs SET state='scheduled',reason=NULL,version=version+1 WHERE id=? AND state='cancelled' AND reason=?",job,GaveWayReason)==1)
            store.Db.Execute("UPDATE recordings SET status='growing',capture_phase='scheduled',finished_ms=NULL,version=version+1 WHERE job_id=?",job);
    }

    internal IReadOnlyList<IReadOnlyDictionary<string,object?>> Active() =>
        store.Db.Query("SELECT id,owner_id FROM series_subscriptions WHERE mode='auto' ORDER BY favourite DESC,id");
}

internal sealed class SeriesWatchWorker(SeriesWatch watch,DvrStore store,RetentionService retention,IConfiguration config,ILogger<SeriesWatchWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            using var work=store.Activity.TryEnter(out _);
            if(work is null) continue;
            IReadOnlyList<IReadOnlyDictionary<string,object?>> active;
            try { active=watch.Active(); }
            catch(NativeSqliteException) { logger.LogWarning("Series subscriptions could not be read"); continue; }
            foreach(var row in active)
            {
                try { await watch.CheckAsync((string)row["owner_id"]!,(string)row["id"]!,ct); }
                catch(Exception e) when(e is not OperationCanceledException) { logger.LogWarning("Series check did not complete for {Rule}",row["id"]); }
            }
            try { KeepLast.Run(store,retention,config["Dvr:PlexExportRoot"],ct); }
            catch(Exception e) when(e is not OperationCanceledException) { logger.LogWarning("Older episodes could not be cleaned up {Type}",e.GetType().Name); }
        } while(await timer.WaitForNextTickAsync(ct));
    }
}
