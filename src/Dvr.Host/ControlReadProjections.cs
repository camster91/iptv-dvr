namespace Dvr.Host;

// Pure database projections shared by the authenticated HTTP dispatcher and
// the native local-RPC read surface. No transport context is accepted here.
internal static class ControlReadProjections
{
    internal static object Jobs(DvrStore store, int limit, string? cursor)
    {
        var rows = store.Db.Query("SELECT id,channel_id,programme_id,title,start_ms,end_ms,state,recording_id,version,created_ms FROM jobs WHERE (? IS NULL OR id COLLATE BINARY > ?) ORDER BY id COLLATE BINARY LIMIT ?", cursor, cursor, limit + 1);
        var items = rows.Take(limit).Select(r => new Job(
            Id(r["id"]), Id(r["channel_id"]), OptionalId(r["programme_id"]), Text(r["title"]),
            (long)r["start_ms"]!, (long)r["end_ms"]!, JobState(r["state"] as string),
            Id(r["recording_id"]), (long)r["version"]!, (long)r["created_ms"]!)).ToArray();
        return new Page<Job>(items, rows.Count > limit ? items[^1].Id : null);
    }

    internal static object Recordings(DvrStore store, int limit, string? cursor)
    {
        var rows = store.Db.Query("SELECT id,job_id,title,status,started_ms,finished_ms,keep_flag,gap_count,has_media,version,deletion_state,coverage_uncertain,capture_phase FROM recordings WHERE (? IS NULL OR id COLLATE BINARY > ?) ORDER BY id COLLATE BINARY LIMIT ?", cursor, cursor, limit + 1);
        var items = rows.Take(limit).Select(r => new Recording(
            Id(r["id"]), Id(r["job_id"]), Text(r["title"]), RecordingState(r["status"] as string),
            r["started_ms"] as long?, r["finished_ms"] as long?, (long)r["keep_flag"]! == 1,
            (long)r["gap_count"]!, (long)r["has_media"]! == 1, (long)r["version"]!,
            DeletionState(r["deletion_state"] as string), (long)r["coverage_uncertain"]! == 1,
            CapturePhase(r["capture_phase"] as string))).ToArray();
        return new Page<Recording>(items, rows.Count > limit ? items[^1].Id : null);
    }

    private static string Id(object? value) => value is string id && LocalMcpControlService.LiteralId(id)
        ? id : throw new InvalidOperationException();
    private static string? OptionalId(object? value) => value is null ? null : Id(value);
    private static string Text(object? value) => LocalMcpEndpoints.Clip(value as string ?? string.Empty);
    private static string JobState(string? value) => value switch
    {
        "scheduled" or "recording" or "blocked" or "finalizing" or "complete" or "partial" or "failed" or "cancelled" or "missed" or "interrupted" => value,
        _ => "unknown"
    };
    private static string RecordingState(string? value) => value switch
    {
        "scheduled" or "recording" or "growing" or "finalizing" or "complete" or "partial" or "failed" or "cancelled" or "missed" or "interrupted" or "deleted" => value,
        _ => "unknown"
    };
    private static string DeletionState(string? value) => value switch
    {
        "none" or "pending" or "deleting" or "failed" or "deleted" or "complete" => value,
        _ => "unknown"
    };
    private static string CapturePhase(string? value) => value switch
    {
        "scheduled" or "starting" or "recording" or "capturing" or "draining" or "finalizing" or "complete" or "partial" or "failed" or "cancelled" or "finished" or "stopped" or "interrupted" or "quarantine" or "lost" => value,
        _ => "unknown"
    };

    private sealed record Page<T>(T[] Items, string? NextCursor);
    private sealed record Job(string Id, string ChannelId, string? ProgrammeId, string Title,
        long StartMs, long EndMs, string State, string RecordingId, long Version, long CreatedMs);
    private sealed record Recording(string Id, string JobId, string Title, string Status,
        long? StartedMs, long? FinishedMs, bool Keep, long GapCount, bool HasMedia, long Version,
        string DeletionState, bool CoverageUncertain, string CapturePhase);
}
