using Dvr.Core;

namespace Dvr.Host;

internal static class Replies
{
    internal static IResult Problem(int status, string code) => Results.Json(new { type = "about:blank", title = code, status, code, requestId = Guid.NewGuid().ToString("N") }, statusCode: status);
    internal static string SafeCode(Exception ex) => ex is ScheduleException schedule ? schedule.Message switch
    {
        "programme-not-found" or "programme-channel-unavailable" or "programme-already-ended" or
        "one-ingest-conflict" or "court-overlap-limit" or "airing-already-booked" or "verified-episode-identity-required" or
        "recording-review-required" => schedule.Message,
        _ => "operation-failed"
    } : ex is ArgumentException or InvalidOperationException or FormatException ? ex.Message.Split(':')[0] : "operation-failed";
    internal static object SourceDto(IReadOnlyDictionary<string, object?> row) => new { id = row["id"], name = row["name"], enabled = (long)row["enabled"]! == 1, version = row["version"], playlistConfigured = (long)row["playlist_configured"]! == 1, epgConfigured = (long)row["epg_configured"]! == 1, lastImportAtUtc = row["last_import_ms"] is long ms ? (DateTimeOffset?)DateTimeOffset.FromUnixTimeMilliseconds(ms) : null, ingestLimit = IngestPolicy.Max, externalSessions = "unknown", catchupSupported = false };
    internal static IResult SetKeep(string id, bool keep, RecordingLibraryCommands commands)
    {
        try { commands.BrowserKeep(id, keep); return Results.Ok(new { id, keep }); }
        catch (LibraryCommandRefusal) { return Problem(409, "recording-not-keepable"); }
        catch (LibraryCommandOutcomeUnknown) { return Problem(503, "machine-command-outcome-unknown"); }
    }
}
