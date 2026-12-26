namespace Dvr.Host;

internal sealed record RecordingTimesRequest(int? MinutesBefore, int? MinutesAfter);

// Lets the owner stop a recording that is running, and change how much extra time a booking gets.
internal static class RecordingTimes
{
    internal const int MostBefore = 60, MostAfter = 180;

    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS stopped_recordings(recording_id TEXT PRIMARY KEY,at_ms INTEGER NOT NULL) WITHOUT ROWID;
        """);

    internal static void MapRecordingTimes(this RouteGroupBuilder api)
    {
        api.MapPost("/jobs/{id}/stop", (string id, DvrStore store) => Answer(() => Stop(store, id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
        api.MapPut("/jobs/{id}/times", (string id, RecordingTimesRequest request, DvrStore store) =>
            Answer(() => Change(store, id, request, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
    }

    private static IResult Answer(Func<object> work)
    {
        try { return Results.Ok(work()); }
        catch (FindException refusal) { return Results.Json(new { code = refusal.Code }, statusCode: refusal.Status); }
    }

    // What was recorded so far is kept as a finished recording.
    internal static object Stop(DvrStore store, string id, long now) => store.Db.Transaction<object>(() =>
    {
        var job = Find(store.Db, id);
        if (job["state"] is not "recording" && !(job["state"] is "scheduled" && job["has_media"] is 1L)) throw new FindException(409, "recording-not-running");
        store.Db.Execute("INSERT OR IGNORE INTO stopped_recordings(recording_id,at_ms) VALUES(?,?)", job["recording_id"], now);
        store.Db.Execute("UPDATE jobs SET end_ms=MIN(end_ms,MAX(start_ms+1,?)),version=version+1 WHERE id=?", now, id);
        return new { id, state = "stopping" };
    });

    internal static object Change(DvrStore store, string id, RecordingTimesRequest request, long now) => store.Db.Transaction<object>(() =>
    {
        if (request.MinutesBefore is < 0 or > MostBefore || request.MinutesAfter is < 0 or > MostAfter) throw new FindException(422, "recording-times-invalid");
        var job = Find(store.Db, id);
        var running = job["state"] is "recording";
        if (!running && job["state"] is not "scheduled" || Stopped(store.Db, (string)job["recording_id"]!)) throw new FindException(409, "recording-times-fixed");
        long showStart = (long)job["show_start"]!, showEnd = (long)job["show_end"]!, start = (long)job["start_ms"]!, end = (long)job["end_ms"]!;
        // A recording that has begun can't begin earlier.
        if (request.MinutesBefore is { } before && !running && start > now) start = showStart - before * 60_000L;
        if (request.MinutesAfter is { } after) end = showEnd + after * 60_000L;
        if (end <= now) throw new FindException(409, "recording-times-over");
        var room = ExtraTime.Fit(store.Db, (string)job["title"]!, start, end, showStart, showEnd, id);
        if (room.Refused is not null) throw new FindException(409, room.Refused);
        ExtraTime.MakeRoom(store.Db, room);
        store.Db.Execute("UPDATE jobs SET start_ms=?,end_ms=?,version=version+1 WHERE id=?", running ? job["start_ms"] : room.StartMs, room.EndMs, id);
        return new { id, startMs = running ? (long)job["start_ms"]! : room.StartMs, endMs = room.EndMs, shortened = room.EndMs < end || !running && room.StartMs > start };
    });

    // The guide now lists a later end for a show that is being recorded: go on for that much longer.
    internal static bool RunsLate(NativeSqlite db, string id, long laterMs, long showEndMs)
    {
        var job = Find(db, id);
        if (job["state"] is not "recording" || Stopped(db, (string)job["recording_id"]!)) return false;
        var room = ExtraTime.Fit(db, (string)job["title"]!, (long)job["start_ms"]!, (long)job["end_ms"]! + laterMs, (long)job["show_start"]!, showEndMs, id);
        if (room.Refused is not null || room.EndMs <= (long)job["end_ms"]!) return false;
        ExtraTime.MakeRoom(db, room);
        db.Execute("UPDATE jobs SET end_ms=?,version=version+1 WHERE id=?", room.EndMs, id);
        return true;
    }

    internal static bool Stopped(NativeSqlite db, string recordingId) =>
        db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM stopped_recordings WHERE recording_id=?)", recordingId) == 1;

    private static IReadOnlyDictionary<string, object?> Find(NativeSqlite db, string id) => db.Query("""
        SELECT j.*,COALESCE(p.start_ms,j.start_ms) AS show_start,COALESCE(p.end_ms,j.end_ms) AS show_end,
          EXISTS(SELECT 1 FROM recording_segments s WHERE s.recording_id=j.recording_id) AS has_media
        FROM jobs j LEFT JOIN programmes p ON p.id=j.programme_id WHERE j.id=? AND j.recording_id IS NOT NULL
        """, id).SingleOrDefault() ?? throw new FindException(404, "job-not-found");
}
