using System.Text.Json;
using Dvr.Core;
using Microsoft.AspNetCore.Mvc;
using static Dvr.Host.Replies;

namespace Dvr.Host;

// Bookings and recordings: list, cancel, keep, delete and download without ads.
internal static class RecordingEndpoints
{
    internal static void MapRecordings(this RouteGroupBuilder api, bool showPlexLiveLink)
    {
        api.MapGet("/jobs", (DvrStore store, string? view, string? cursor, int? limit) =>
            RecordingListPages.Jobs(store.Db, view, cursor, limit));
        api.MapPost("/jobs/{id}/cancel", (string id, RecordingLibraryCommands commands) =>
        {
            try { commands.BrowserCancel(id); return Results.Ok(new { id, state = "cancelled" }); }
            catch (LibraryCommandRefusal refusal)
            {
                return Problem(409, refusal.Code == "recording-stop-pending-not-supported"
                    ? refusal.Code : "job-not-cancellable");
            }
            catch (LibraryCommandOutcomeUnknown) { return Problem(503, "machine-command-outcome-unknown"); }
        });
        api.MapGet("/recordings", (DvrStore store, HttpContext ctx, string? filter, string? cursor, int? limit, string? search) =>
            RecordingListPages.Recordings(store.Db, filter, cursor, limit, search, showPlexLiveLink ? ctx.RequestServices.GetService<PlexRecordingTuner>()?.CurrentRecording() : null));
        api.MapGet("/recordings/{id}/plex-live", (string id, HttpContext ctx, IConfiguration config) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var current = showPlexLiveLink ? ctx.RequestServices.GetService<PlexRecordingTuner>()?.CurrentRecording() : null;
            return Results.Ok(new { guideUrl = current == id ? PlexRecordingTuner.GuideUrl(config) : null });
        });
        api.MapGet("/recordings/{id}/commercial-export", (string id, HttpContext ctx, DvrStore store, StorageGate storage) =>
        {
            var export = store.Db.Query("""
                SELECT e.relative_path,e.file_volume,e.file_id,e.byte_length
                FROM commercial_exports e JOIN recordings r ON r.id=e.recording_id
                WHERE e.recording_id=? AND e.state='published' AND r.deletion_state='none' AND r.has_media=1
                  AND r.status IN ('complete','partial')
                """, id).SingleOrDefault();
            if (export is null || export["relative_path"] is not string relative ||
                export["file_volume"] is not string volume || export["file_id"] is not string fileId ||
                export["byte_length"] is not long length || length <= 0)
                return Problem(404, "commercial-export-unavailable");

            var parts = relative.Split('/');
            if (parts.Length != 2 || parts[0] != "Other" || parts[1].IndexOfAny(FileNames.Forbidden) >= 0 ||
                !CommercialRemovalWorker.IsCopy(parts[1]) ||
                storage.ConfigurationIssue() is not null)
                return Problem(404, "commercial-export-unavailable");

            try
            {
                var path = Path.GetFullPath(Path.Combine(store.MediaRoot, parts[0], parts[1]));
                var stream = OwnedFileDeletion.OpenVerifiedRead(path, new FileIdentity(volume, fileId), length);
                ctx.Response.Headers.CacheControl = "private, no-store";
                return Results.File(stream, "video/x-matroska", parts[1], enableRangeProcessing: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                return Problem(404, "commercial-export-unavailable");
            }
        });
        api.MapDelete("/recordings/{id}", (string id, RetentionService retention) => retention.Remove(id));
        api.MapPost("/recordings/{id}/keep", (string id, RecordingLibraryCommands commands) => SetKeep(id, true, commands));
        api.MapPost("/recordings/{id}/unkeep", (string id, RecordingLibraryCommands commands) => SetKeep(id, false, commands));
    }
}
