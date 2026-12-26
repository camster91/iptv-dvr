using System.Text.Json;
using Dvr.Core;
using Microsoft.AspNetCore.Mvc;
using static Dvr.Host.Replies;

namespace Dvr.Host;

// Providers, their channels and the plain guide listing.
internal static class CatalogEndpoints
{
    internal static void MapCatalog(this RouteGroupBuilder api)
    {
        api.MapGet("/sources", (DvrStore store) => Results.Ok(new { items = store.Db.Query("SELECT id,name,enabled,version,last_import_ms,playlist_ref IS NOT NULL AS playlist_configured,epg_ref IS NOT NULL AS epg_configured FROM sources ORDER BY name").Select(SourceDto), nextCursor = (string?)null }));
        api.MapPost("/sources", async (SourceWrite request, DvrStore store, IConfiguration config, CancellationToken ct) =>
        {
            if (request.Name.Length is < 1 or > 100) return Problem(422, "invalid-source-name");
            var id = request.Id ?? Guid.NewGuid().ToString("N");
            using var sourceLock = await store.LockSourceAsync(id, ct);
            var existing = store.Db.Query("SELECT playlist_ref,epg_ref FROM sources WHERE id=?", id).SingleOrDefault();
            var oldPlaylistRef = existing?["playlist_ref"] as string; var oldEpgRef = existing?["epg_ref"] as string;
            var playlistRef = oldPlaylistRef; var epgRef = oldEpgRef; var createdSecrets = new List<string>();
            var allowLoopback = bool.TryParse(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"), out var test) && test;
            if (request.ClearPlaylist && !string.IsNullOrWhiteSpace(request.PlaylistUrl)) return Problem(422, "playlist-clear-and-replace-conflict");
            if (request.ClearEpg && !string.IsNullOrWhiteSpace(request.EpgUrl)) return Problem(422, "epg-clear-and-replace-conflict");
            if (request.ClearPlaylist) playlistRef = null;
            if (request.ClearEpg) epgRef = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(request.PlaylistUrl)) { InputPolicy.ParseSourceUrl(request.PlaylistUrl, allowLoopback); playlistRef = store.Secrets.Put("playlist-" + id + "-" + Guid.NewGuid().ToString("N"), request.PlaylistUrl); createdSecrets.Add(playlistRef); }
                if (!string.IsNullOrWhiteSpace(request.EpgUrl)) { InputPolicy.ParseSourceUrl(request.EpgUrl, allowLoopback); epgRef = store.Secrets.Put("epg-" + id + "-" + Guid.NewGuid().ToString("N"), request.EpgUrl); createdSecrets.Add(epgRef); }
                store.Db.Transaction(() => store.Db.Execute("INSERT INTO sources(id,name,playlist_ref,epg_ref,enabled,version) VALUES(?,?,?,?,?,1) ON CONFLICT(id) DO UPDATE SET name=excluded.name,playlist_ref=excluded.playlist_ref,epg_ref=excluded.epg_ref,enabled=excluded.enabled,version=sources.version+1", id, request.Name, playlistRef, epgRef, request.Enabled));
            }
            catch (Exception ex)
            {
                foreach (var secret in createdSecrets) store.Secrets.Delete(secret);
                if (ex is ArgumentException) return Problem(422, ex.Message);
                throw;
            }
            if (oldPlaylistRef is not null && oldPlaylistRef != playlistRef) store.DeleteSecretIfUnreferenced(oldPlaylistRef);
            if (oldEpgRef is not null && oldEpgRef != epgRef) store.DeleteSecretIfUnreferenced(oldEpgRef);
            return Results.Created($"/api/v1/sources/{id}", SourceDto(store.Db.Query("SELECT id,name,enabled,version,last_import_ms,playlist_ref IS NOT NULL AS playlist_configured,epg_ref IS NOT NULL AS epg_configured FROM sources WHERE id=?", id).Single()));
        });
        api.MapPost("/sources/{id}/imports", async (string id, LocalMcpMetadataService metadata, ILogger<CatalogImporter> logger, CancellationToken ct) =>
        {
            try { var result = await metadata.RefreshLegacyAsync(id, ct); return Results.Ok(result); }
            catch (LocalMcpMetadataException ex) { return Problem(ex.Status,ex.Code); }
            catch (Exception ex)
            {
                var code = ImportFailure.Code(ex);
                // Never pass the exception object, message, URI or upstream body to logging.
                logger.LogWarning("Catalogue import failed: {Code}", code);
                return Problem(422, code);
            }
        });

        api.MapGet("/channels", (DvrStore store) => Results.Ok(new { items = store.Db.Query("SELECT id,name,guide_key,suggested_guide_key,guide_override_state,enabled,version FROM channels ORDER BY name"), nextCursor = (string?)null }));
        api.MapPatch("/channels/{id}", async (string id, ChannelPatch request, DvrStore store, CancellationToken ct) =>
        {
            if ((request.ClearGuideKey && request.GuideKey is not null) ||
                (request.RestoreProviderGuide && (request.ClearGuideKey || request.GuideKey is not null)))
                return Problem(422, "guide-key-clear-and-replace-conflict");
            try
            {
                var reply = await new ChannelCommands(store).UpdateAsync(null, id, request.ExpectedVersion, null, null,
                    request.Enabled, request.RestoreProviderGuide ? "provider" : request.ClearGuideKey ? "clear" : request.GuideKey is not null ? "set" : "preserve",
                    request.GuideKey, ct,request.RecordingReviewId);
                return Results.Ok(reply.Legacy);
            }
            catch (LibraryCommandRefusal refusal) { return Problem(refusal.Status, refusal.Code); }
            catch (LibraryCommandOutcomeUnknown) { return Problem(503, "machine-command-outcome-unknown"); }
        });
        api.MapGet("/guide", (long? fromUtcMs, long? toUtcMs, bool? includeDisabled, HttpContext ctx, DvrStore store) =>
        {
            var query = ctx.Request.Query;
            var limit = 50;
            var offset = 0;
            if (query.TryGetValue("limit", out var rawLimit) &&
                (rawLimit.Count != 1 || !int.TryParse(rawLimit[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 200))
                return Problem(422, "guide-limit-invalid");
            if (query.TryGetValue("offset", out var rawOffset) &&
                (rawOffset.Count != 1 || !int.TryParse(rawOffset[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out offset) || offset < 0))
                return Problem(422, "guide-offset-invalid");
            var search = query["search"].ToString();
            if (query["search"].Count > 1 || search.Length > 120) return Problem(422, "guide-search-invalid");
            var from = fromUtcMs ?? DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds();
            const long maximumWindow = 7L * 24 * 60 * 60 * 1000;
            if (toUtcMs is null && from > long.MaxValue - maximumWindow) return Problem(422, "guide-window-invalid");
            var to = toUtcMs ?? from + maximumWindow;
            if (to <= from || (decimal)to - from > maximumWindow) return Problem(422, "guide-window-invalid");
            var lastImport = store.Db.Scalar<long>("SELECT MAX(last_import_ms) FROM sources WHERE enabled=1");
            var stale = lastImport == 0 || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lastImport > TimeSpan.FromHours(24).TotalMilliseconds;
            var importedChannelCount = store.Db.Scalar<long>("SELECT COUNT(*) FROM channels");
            var enabledChannelCount = store.Db.Scalar<long>("SELECT COUNT(*) FROM channels WHERE enabled=1");
            var rows = store.Db.Query("SELECT p.id,p.channel_id,p.title,p.start_ms,p.end_ms,p.episode_key,p.identity,p.category,c.name AS channel_name,c.enabled AS channel_enabled FROM programmes p JOIN guide_eligible_channels c ON c.id=p.channel_id WHERE (?=1 OR c.enabled=1) AND p.projection_state='current' AND c.catalog_state='active' AND p.end_ms>? AND p.start_ms<? AND (?='' OR INSTR(LOWER(p.title),LOWER(?))>0 OR INSTR(LOWER(c.name),LOWER(?))>0) ORDER BY p.start_ms,p.id LIMIT ? OFFSET ?", includeDisabled == true ? 1 : 0, from, to, search, search, search, limit + 1, offset);
            var hasMore = rows.Count > limit;
            return Results.Ok(new {
                generatedAtUtc = DateTimeOffset.UtcNow,
                staleGuide = stale,
                lastImportAtUtc = lastImport == 0 ? null : (DateTimeOffset?)DateTimeOffset.FromUnixTimeMilliseconds(lastImport),
                importedChannelCount,
                enabledChannelCount,
                programmes = rows.Take(limit).ToArray(),
                hasMore,
                nextOffset = hasMore ? (long?)((long)offset + limit) : null,
                nextCursor = (string?)null
            });
        });

        api.MapPost("/schedules", (ScheduleRequest request, SchedulingService scheduler) =>
        {
            try { var result = scheduler.ReplayLegacyOrRequireReview(request.ProgrammeId); return result.Created ? Results.Created($"/api/v1/jobs/{result.JobId}", new { id = result.JobId, recordingId = result.RecordingId, state = result.State }) : Results.Ok(new { id = result.JobId, recordingId = result.RecordingId, state = result.State, idempotentReplay = true }); }
            catch (Exception ex) when (ex is ScheduleException or ArgumentException or OverflowException) { return Problem(409, SafeCode(ex)); }
        });
        api.MapPost("/series-rules", (SeriesRuleRequest request, SchedulingService scheduler) =>
        {
            // Rules and existing bookings are retained. New automation cannot bypass
            // the exact-feed intent's authoritative admission boundary.
            return Problem(409, "series-automation-review-required");
        });
    }
}
