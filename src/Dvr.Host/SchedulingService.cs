using Dvr.Core;

namespace Dvr.Host;

internal sealed class SchedulingService(DvrStore store)
{
    // Production legacy route: replay remains read-only and precedes admission.
    // The transaction primitives below remain available to admitted intents and
    // direct scheduler fixtures; routes must use this explicit boundary.
    internal ScheduleResult ReplayLegacyOrRequireReview(string programmeId)
    {
        return store.Db.Transaction(() =>
        {
            var existing = store.Db.Query("SELECT id,recording_id,state FROM jobs WHERE programme_id=?", programmeId).SingleOrDefault();
            if (existing is not null)
                return new ScheduleResult((string)existing["id"]!, (string)existing["recording_id"]!, (string)existing["state"]!, false);
            var channel = store.Db.Query("SELECT c.enabled,c.catalog_state FROM programmes p JOIN guide_eligible_channels c ON c.id=p.channel_id WHERE p.id=?", programmeId).SingleOrDefault()
                ?? throw new ScheduleException("programme-not-found");
            if ((long)channel["enabled"]! != 1 || (string)channel["catalog_state"]! != "active")
                throw new ScheduleException("programme-channel-unavailable");
            throw new ScheduleException("recording-review-required");
        });
    }

    internal ScheduleResult ScheduleOnce(string programmeId, int prePaddingSeconds, int postPaddingSeconds, long nowMs)
    {
        SchedulePlanner.ValidatePadding(prePaddingSeconds, postPaddingSeconds);
        return store.Db.Transaction(() => ScheduleOnceInTransaction(programmeId, prePaddingSeconds, postPaddingSeconds, nowMs));
    }

    internal ScheduleResult ScheduleOnceInTransaction(string programmeId, int prePaddingSeconds, int postPaddingSeconds, long nowMs)
    {
        if (!store.Db.IsInTransaction) throw new InvalidOperationException("schedule-transaction-required");
        SchedulePlanner.ValidatePadding(prePaddingSeconds, postPaddingSeconds);
            var existing = store.Db.Query("SELECT id,recording_id,state FROM jobs WHERE programme_id=?", programmeId).SingleOrDefault();
            if (existing is not null && !CanBookAgain((string)existing["id"]!)) return new ScheduleResult((string)existing["id"]!, (string)existing["recording_id"]!, (string)existing["state"]!, false);
            var programme = store.Db.Query("SELECT p.*,c.enabled,c.catalog_state FROM programmes p JOIN guide_eligible_channels c ON c.id=p.channel_id WHERE p.id=?", programmeId).SingleOrDefault()
                ?? throw new ScheduleException("programme-not-found");
            if ((long)programme["enabled"]! != 1 || (string)programme["catalog_state"]! != "active") throw new ScheduleException("programme-channel-unavailable");
            if ((string)programme["projection_state"]! != "current" || programme["airing_id"] is string canonicalId && store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN channels c ON c.source_id=g.source_id AND c.guide_key=g.guide_key WHERE a.id=? AND a.current=1 AND c.id=? AND c.catalog_state='active'", canonicalId, programme["channel_id"]) != 1)
                throw new ScheduleException("programme-channel-unavailable");
            var (start, end) = SchedulePlanner.PaddedWindow((long)programme["start_ms"]!, (long)programme["end_ms"]!, prePaddingSeconds, postPaddingSeconds);
            if (end <= nowMs) throw new ScheduleException("programme-already-ended");
            var room = ExtraTime.Fit(store.Db, (string)programme["title"]!, start, end, (long)programme["start_ms"]!, (long)programme["end_ms"]!);
            if (room.Refused is not null) throw new ScheduleException(room.Refused);
            ExtraTime.MakeRoom(store.Db, room);
            (start, end) = (room.StartMs, room.EndMs);
            var late = nowMs > (long)programme["start_ms"]!;
            if (existing is not null)
            {
                store.Db.Execute("UPDATE jobs SET state='scheduled',start_ms=?,end_ms=?,reason=?,version=version+1 WHERE id=?", start, end, late ? "late-start" : null, existing["id"]);
                store.Db.Execute("UPDATE recordings SET status='growing',capture_phase='scheduled',finished_ms=NULL,coverage_uncertain=?,version=version+1 WHERE id=?", late, existing["recording_id"]);
                return new ScheduleResult((string)existing["id"]!, (string)existing["recording_id"]!, "scheduled", true);
            }
            var jobId = Guid.NewGuid().ToString("N"); var recordingId = Guid.NewGuid().ToString("N");
            store.Db.Execute("INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,reason,recording_id,created_ms) VALUES(?,?,?,?,?,?,'scheduled',?,?,?)", jobId, programme["channel_id"], programmeId, programme["title"], start, end, late ? "late-start" : null, recordingId, nowMs);
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,coverage_uncertain) VALUES(?,?,?,'growing',?)", recordingId, jobId, programme["title"], late);
            CaptureSpool.Assign(store, recordingId);
            return new ScheduleResult(jobId, recordingId, "scheduled", true);
    }

    // A booking that was cancelled before it recorded anything may be made again.
    internal bool CanBookAgain(string jobId) => store.Db.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM jobs j JOIN recordings r ON r.id=j.recording_id AND r.job_id=j.id
          WHERE j.id=? AND j.state='cancelled' AND r.has_media=0 AND r.deletion_state='none' AND r.capture_phase='cancelled'
            AND NOT EXISTS(SELECT 1 FROM ingest_leases l WHERE l.job_id=j.id) AND NOT EXISTS(SELECT 1 FROM recording_segments s WHERE s.recording_id=r.id))
        """, jobId) == 1;

    internal SeriesResult UpsertSeries(string programmeId, int prePaddingSeconds, int postPaddingSeconds, long nowMs)
    {
        SchedulePlanner.ValidatePadding(prePaddingSeconds, postPaddingSeconds);
        return store.Db.Transaction(() =>
        {
            var programme = store.Db.Query("SELECT p.*,c.enabled,c.catalog_state FROM programmes p JOIN guide_eligible_channels c ON c.id=p.channel_id WHERE p.id=? AND p.identity='verified' AND p.episode_key IS NOT NULL", programmeId).SingleOrDefault()
                ?? throw new ScheduleException("verified-episode-identity-required");
            if ((long)programme["enabled"]! != 1 || (string)programme["catalog_state"]! != "active") throw new ScheduleException("programme-channel-unavailable");
            if ((string)programme["projection_state"]! != "current" || programme["airing_id"] is string canonicalId && store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id JOIN channels c ON c.source_id=g.source_id AND c.guide_key=g.guide_key WHERE a.id=? AND a.current=1 AND c.id=? AND c.catalog_state='active'", canonicalId, programme["channel_id"]) != 1)
                throw new ScheduleException("programme-channel-unavailable");
            var existing = store.Db.Query("SELECT id FROM series_rules WHERE channel_id=? AND title=?", programme["channel_id"], programme["title"]).SingleOrDefault();
            var ruleId = existing is null ? Guid.NewGuid().ToString("N") : (string)existing["id"]!;
            store.Db.Execute("INSERT INTO series_rules(id,channel_id,title,pre_padding_seconds,post_padding_seconds,created_ms) VALUES(?,?,?,?,?,?) ON CONFLICT(channel_id,title) DO UPDATE SET enabled=1,pre_padding_seconds=excluded.pre_padding_seconds,post_padding_seconds=excluded.post_padding_seconds,version=series_rules.version+1", ruleId, programme["channel_id"], programme["title"], prePaddingSeconds, postPaddingSeconds, nowMs);
            var count = MaterializeRule(ruleId, nowMs);
            return new SeriesResult(ruleId, count);
        });
    }

    internal int MaterializeAll(long nowMs) => store.Db.Transaction(() =>
    {
        var total = 0;
        foreach (var rule in store.Db.Query("SELECT id FROM series_rules WHERE enabled=1")) total += MaterializeRule((string)rule["id"]!, nowMs);
        return total;
    });

    // Caller owns this source's gate and the catalogue publication transaction.
    internal int MaterializeSourceInTransaction(string sourceId, long nowMs, CancellationToken ct)
    {
        if (!store.Db.IsInTransaction) throw new InvalidOperationException("catalog-transaction-required");
        ct.ThrowIfCancellationRequested();
        // Import publishes metadata only. Existing rules and bookings remain
        // intact, but expansion needs authoritative filesystem/ownership admission
        // outside this outer SQLite transaction before it can resume.
        return 0;
    }

    private int MaterializeRule(string ruleId, long nowMs, CancellationToken ct = default)
    {
        var rule = store.Db.Query("SELECT * FROM series_rules WHERE id=? AND enabled=1", ruleId).SingleOrDefault();
        if (rule is null || store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_eligible_channels WHERE id=? AND enabled=1 AND catalog_state='active'", rule["channel_id"]) != 1) return 0;
        var canonicalGuide = store.Db.Scalar<string>("SELECT g.id FROM source_guides g JOIN channels c ON c.source_id=g.source_id AND c.guide_key=g.guide_key WHERE c.id=? AND c.catalog_state='active' AND c.enabled=1", rule["channel_id"]);
        if (canonicalGuide is not null)
        {
            foreach (var canonical in store.Db.Query("SELECT id,episode_key FROM guide_airings WHERE guide_id=? AND current=1 AND title=? AND identity='verified' AND episode_key IS NOT NULL AND end_ms>? ORDER BY start_ms,id", canonicalGuide, rule["title"], nowMs))
            {
                ct.ThrowIfCancellationRequested();
                if (store.Db.Scalar<long>("SELECT COUNT(*) FROM series_episode_claims WHERE rule_id=? AND episode_key=?", ruleId, canonical["episode_key"]) != 0) continue;
                GuideCatalog.Materialize(store.Db, (string)rule["channel_id"]!, (string)canonical["id"]!);
            }
        }
        var created = 0;
        foreach (var airing in store.Db.Query("SELECT p.* FROM programmes p WHERE p.channel_id=? AND p.title=? AND p.identity='verified' AND p.episode_key IS NOT NULL AND p.end_ms>? AND p.projection_state='current' AND (? IS NULL OR EXISTS(SELECT 1 FROM guide_airings a WHERE a.id=p.airing_id AND a.guide_id=? AND a.current=1)) ORDER BY p.start_ms,p.id", rule["channel_id"], rule["title"], nowMs, canonicalGuide, canonicalGuide))
        {
            ct.ThrowIfCancellationRequested();
            var episode = (string)airing["episode_key"]!;
            if (store.Db.Scalar<long>("SELECT COUNT(*) FROM series_episode_claims WHERE rule_id=? AND episode_key=?", ruleId, episode) > 0) continue;
            var existingJob=store.Db.Query("SELECT id,state,reason FROM jobs WHERE programme_id=?",airing["id"]).SingleOrDefault();
            if(existingJob is not null)
            {
                var disposition=(string)existingJob["state"]!;store.Db.Execute("INSERT INTO series_episode_claims(rule_id,episode_key,programme_id,job_id,disposition,reason,created_ms) VALUES(?,?,?,?,?,?,?)",ruleId,episode,airing["id"],existingJob["id"],disposition,existingJob["reason"],nowMs);continue;
            }
            var (start, end) = SchedulePlanner.PaddedWindow((long)airing["start_ms"]!, (long)airing["end_ms"]!, Convert.ToInt32(rule["pre_padding_seconds"]), Convert.ToInt32(rule["post_padding_seconds"]));
            if (BookingLimits.Conflict(store.Db, (string)airing["title"]!, start, end) is { } conflict)
            {
                var conflictJob=Guid.NewGuid().ToString("N");var conflictRecording=Guid.NewGuid().ToString("N");
                store.Db.Execute("INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,reason,recording_id,created_ms) VALUES(?,?,?,?,?,?,'conflict',?,?,?)",conflictJob,airing["channel_id"],airing["id"],airing["title"],start,end,conflict,conflictRecording,nowMs);
                store.Db.Execute("INSERT INTO series_episode_claims(rule_id,episode_key,programme_id,job_id,disposition,reason,created_ms) VALUES(?,?,?,?,'conflict',?,?)", ruleId, episode, airing["id"],conflictJob, conflict, nowMs);
                continue;
            }
            var jobId = Guid.NewGuid().ToString("N"); var recordingId = Guid.NewGuid().ToString("N");
            store.Db.Execute("INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,reason,recording_id,created_ms) VALUES(?,?,?,?,?,?,'scheduled',?,?,?)", jobId, airing["channel_id"], airing["id"], airing["title"], start, end, nowMs > (long)airing["start_ms"]! ? "late-start" : null, recordingId, nowMs);
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,coverage_uncertain) VALUES(?,?,?,'growing',?)", recordingId, jobId, airing["title"], nowMs > (long)airing["start_ms"]!);
            CaptureSpool.Assign(store, recordingId);
            store.Db.Execute("INSERT INTO series_episode_claims(rule_id,episode_key,programme_id,job_id,disposition,created_ms) VALUES(?,?,?,?,'scheduled',?)", ruleId, episode, airing["id"], jobId, nowMs);
            created++;
        }
        return created;
    }
}

internal sealed record ScheduleResult(string JobId, string RecordingId, string State, bool Created);
internal sealed record SeriesResult(string RuleId, int ScheduledOccurrences);
internal sealed class ScheduleException(string code) : Exception(code);
