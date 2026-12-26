namespace Dvr.Host;

// A guide update often moves a show by a few minutes or an hour. The booking was made from the old listing, which
// is then gone, so the recorder would refuse it. This moves waiting bookings to the show's new time.
internal static class BookingMoves
{
    internal const long Farthest = 3 * 3_600_000;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS booking_moves(job_id TEXT NOT NULL,at_ms INTEGER NOT NULL,from_ms INTEGER NOT NULL,to_ms INTEGER NOT NULL,PRIMARY KEY(job_id,at_ms)) WITHOUT ROWID;
        """);

    // Runs inside the guide publication, after the new listings are in.
    internal static int Follow(NativeSqlite db, string sourceId, long now)
    {
        if (!db.IsInTransaction) throw new InvalidOperationException("catalog-transaction-required");
        var moves = new List<(IReadOnlyDictionary<string, object?> Job, long Start, long End, long ShowStart, long ShowEnd)>();
        foreach (var job in db.Query("""
            SELECT j.id,j.title AS booked_as,j.channel_id,j.start_ms,j.end_ms,p.id AS programme_id,p.title,p.start_ms AS was_start,p.end_ms AS was_end,p.episode_key,g.id AS guide_id
            FROM jobs j CROSS JOIN programmes p ON p.id=j.programme_id JOIN channels c ON c.id=j.channel_id JOIN sources s ON s.id=c.source_id
            JOIN source_guides g ON g.source_id=c.source_id AND g.guide_key=c.guide_key AND g.generation=s.catalog_generation+1
            WHERE j.state='scheduled' AND c.source_id=? AND c.catalog_state='active' AND c.enabled=1 AND p.airing_id IS NOT NULL AND p.projection_state='historical'
            ORDER BY j.start_ms,j.id
            """, sourceId))
        {
            var episode = job["episode_key"] as string; var was = (long)job["was_start"]!;
            var options = db.Query("""
                SELECT a.id,a.start_ms,a.end_ms,a.episode_key FROM guide_airings a
                WHERE a.guide_id=? AND a.current=1 AND a.start_ms BETWEEN ? AND ? AND a.end_ms>? AND dvr_fold(a.title)=dvr_fold(?)
                  AND NOT EXISTS(SELECT 1 FROM jobs k JOIN programmes q ON q.id=k.programme_id
                    WHERE q.airing_id=a.id AND k.state<>'cancelled')
                ORDER BY ABS(a.start_ms-?),a.start_ms LIMIT 40
                """, job["guide_id"], was - Farthest, was + Farthest, now, job["title"], was);
            // The same episode wins; an episode known to be another one never does.
            var target = (episode is null ? null : options.FirstOrDefault(o => o["episode_key"] as string == episode))
                ?? options.FirstOrDefault(o => episode is null || o["episode_key"] is null);
            if (target is null) continue;
            // The extra time asked for before and after stays the same.
            var start = (long)target["start_ms"]! - (was - (long)job["start_ms"]!);
            var end = (long)target["end_ms"]! + ((long)job["end_ms"]! - (long)job["was_end"]!);
            var programme = GuideCatalog.Materialize(db, (string)job["channel_id"]!, (string)target["id"]!);
            if (db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs WHERE programme_id=? AND id<>?)", programme, job["id"]) == 1) continue;
            db.Execute("UPDATE jobs SET programme_id=?,start_ms=?,end_ms=?,version=version+1 WHERE id=? AND state='scheduled'", programme, start, end, job["id"]);
            db.Execute("UPDATE OR IGNORE series_episode_claims SET programme_id=? WHERE job_id=?", programme, job["id"]);
            db.Execute("DELETE FROM preroll_checks WHERE job_id=?", job["id"]);
            db.Execute("INSERT OR REPLACE INTO booking_moves(job_id,at_ms,from_ms,to_ms) VALUES(?,?,?,?)", job["id"], now, was, target["start_ms"]);
            moves.Add((job, start, end, (long)target["start_ms"]!, (long)target["end_ms"]!));
        }
        // Checked once everything has moved, so shows that move together aren't held against each other's old times.
        var moved = moves.Count;
        foreach (var (job, start, end, showStart, showEnd) in moves)
        {
            var id = (string)job["id"]!; var title = (string)job["booked_as"]!;
            var room = ExtraTime.Fit(db, title, start, end, showStart, showEnd, id);
            if (room.Refused is null)
            {
                ExtraTime.MakeRoom(db, room);
                db.Execute("UPDATE jobs SET start_ms=?,end_ms=? WHERE id=?", room.StartMs, room.EndMs, id);
                continue;
            }
            // No room at the new time. The booking stays as it was and is tried again with the next guide.
            db.Execute("UPDATE jobs SET programme_id=?,start_ms=?,end_ms=?,version=version+1 WHERE id=?", job["programme_id"], job["start_ms"], job["end_ms"], id);
            db.Execute("UPDATE OR IGNORE series_episode_claims SET programme_id=? WHERE job_id=?", job["programme_id"], id);
            db.Execute("DELETE FROM booking_moves WHERE job_id=? AND at_ms=?", id, now);
            moved--;
        }
        db.Execute("DELETE FROM booking_moves WHERE at_ms<?", now - 90L * 86_400_000);
        return moved;
    }
}
