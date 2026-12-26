namespace Dvr.Host;

internal static class CoreFindEndpoints
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/channels/page", (HttpRequest request, DvrStore store) =>
        {
            var search = request.Query["search"];
            var after = request.Query["after"];
            var listings = request.Query["listings"];
            if (listings.Count > 1 || listings.Count == 1 && listings.ToString() is not ("all" or "with" or "without" or "conflicts"))
                return Results.BadRequest(new { code = "channel-listings-filter-invalid" });
            if (search.Count > 1 || after.Count > 1 || search.ToString().Length > 120 || after.ToString().Length > 128 ||
                after.ToString().Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                return Results.BadRequest(new { code = "channel-page-invalid" });
            // Alphabetical by name; the cursor stays the last channel id and is resolved to its (name,id) position.
            // An unknown cursor (channel removed meanwhile) yields an empty page rather than restarting from the top.
            var conflictColumn=listings.Count==1?",EXISTS(SELECT 1 FROM guide_mapping_conflicts q WHERE q.channel_id=c.id) AS guide_conflict":"";
            var rows = store.Db.Query("SELECT c.id,c.name,c.guide_key,c.suggested_guide_key,c.guide_override_state,c.enabled,c.version"+conflictColumn+" FROM channels c " +
                "WHERE (?='' OR EXISTS(SELECT 1 FROM channels k WHERE k.id=? AND (c.name COLLATE NOCASE>k.name OR (c.name COLLATE NOCASE=k.name AND c.id>k.id)))) " +
                """
                AND (?='' OR INSTR(dvr_fold(c.name),?)>0)
                AND (?='' OR EXISTS(SELECT 1 FROM sources s WHERE s.id=c.source_id
                    AND s.enabled=1 AND c.catalog_state='active' AND c.last_seen_generation=s.catalog_generation
                    AND (?<>'conflicts' OR EXISTS(SELECT 1 FROM guide_mapping_conflicts q WHERE q.channel_id=c.id))
                    AND (? IN ('all','conflicts') OR (?='with')=EXISTS(
                        SELECT 1 FROM source_guides g JOIN guide_airings a ON a.guide_id=g.id
                        WHERE g.source_id=c.source_id AND g.guide_key=c.guide_key AND c.guide_override_state<>'cleared'
                          AND NOT EXISTS(SELECT 1 FROM guide_mapping_conflicts q WHERE q.channel_id=c.id)
                          AND g.generation=s.catalog_generation AND a.generation=s.catalog_generation AND a.current=1 AND a.end_ms>?
                    ))))
                ORDER BY c.name COLLATE NOCASE, c.id LIMIT 41
                """,
                after.ToString(), after.ToString(), FindFold.Normalize(search.ToString()), FindFold.Normalize(search.ToString()),
                listings.ToString(), listings.ToString(), listings.ToString(), listings.ToString(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var page = rows.Take(40).ToArray();
            return Results.Ok(new { items = page, nextCursor = rows.Count > 40 ? page[^1]["id"] as string : null });
        });
        api.MapGet("/stations", (string? search, DvrStore store) => Read(() => StationHealthService.List(store, search ?? "")));
        api.MapGet("/channels/{id}/feed-history", (string id, DvrStore store) => Read(() => StationHealthService.History(store, id)));
        api.MapGet("/channels/{id}/master", (string id, string? search, DvrStore store) =>
            Read(() => GuideMasterService.Read(store,id,search ?? "")));
        api.MapPut("/channels/{id}/master/preference", (string id, GuideMasterService.PreferenceRequest request, DvrStore store) =>
            Read(() => GuideMasterService.Set(store,id,request)));
        api.MapGet("/find/airings/{airingId}/feeds/{feedId}/backups", (string airingId,string feedId,DvrStore store) =>
            Results.Ok(new {items=FeedCaptureHistory.Candidates(store,airingId,feedId)}));
        api.MapGet("/guide/channels", (HttpRequest request, FindService service) => Read(() => service.Guide(request.Query, ((SessionAuth)request.HttpContext.Items[typeof(SessionAuth)]!).UserId)));
        api.MapGet("/guide/favorites", (HttpRequest request, DvrStore store) =>
            Read(() => SessionFavoriteList.Read(store, ((SessionAuth)request.HttpContext.Items[typeof(SessionAuth)]!).UserId, request)));
        api.MapGet("/guide/channels/{guideId}/favorite", (string guideId, HttpContext context, DvrStore store) =>
            Read(() => new GuideFavoriteService(store).Get(((SessionAuth)context.Items[typeof(SessionAuth)]!).UserId, guideId)));
        api.MapPut("/guide/channels/{guideId}/favorite", async (string guideId, HttpContext context, DvrStore store) =>
        {
            try
            {
                using var document = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                var root = document.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                    throw new FindException(422,"favorite-request-invalid");
                bool? favorite = null;
                long? version = null;
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in root.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw new FindException(422,"favorite-request-invalid");
                    switch (property.Name)
                    {
                        case "isFavorite":
                            if (property.Value.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                                throw new FindException(422,"favorite-value-invalid");
                            favorite = property.Value.GetBoolean();
                            break;
                        case "expectedVersion":
                            if (property.Value.ValueKind != System.Text.Json.JsonValueKind.Number || !property.Value.TryGetInt64(out var parsed) || parsed < 0)
                                throw new FindException(422,"favorite-version-invalid");
                            version = parsed;
                            break;
                        default: throw new FindException(422,"favorite-request-invalid");
                    }
                }
                return Read(() => new GuideFavoriteService(store).Set(((SessionAuth)context.Items[typeof(SessionAuth)]!).UserId, guideId, favorite, version));
            }
            catch (System.Text.Json.JsonException) { return Read<GuideFavorite>(() => throw new FindException(422,"favorite-request-invalid")); }
            catch (FindException exception) { return Read<GuideFavorite>(() => throw exception); }
        });
        api.MapGet("/guide/channels/{guideId}/programmes", (string guideId, HttpRequest request, FindService service) => Read(() => service.GuideProgrammes(guideId, request.Query)));
        api.MapGet("/find", (HttpRequest request, FindService service) => Read(() => service.Groups(request.Query)));
        api.MapGet("/find/groups/{groupId}/airings", (string groupId, HttpRequest request, FindService service) => Read(() => service.Airings(groupId, request.Query)));
        api.MapGet("/find/groups/{groupId}/airings/{airingId}", (string groupId, string airingId, HttpRequest request, FindService service) =>
            Read(() => service.Airings(groupId, request.Query, airingId)));
        api.MapGet("/find/airings/{airingId}/feeds", (string airingId, HttpRequest request, FindService service) => Read(() => service.Feeds(airingId, request.Query)));
        api.MapGet("/find/airings/{airingId}/feeds/{feedId}", (string airingId, string feedId, HttpRequest request, FindService service) =>
            Read(() => service.Feeds(airingId, request.Query, feedId)));
    }

    private static IResult Read<T>(Func<T> read)
    {
        try { return Results.Ok(read()); }
        catch (FindException exception)
        {
            return Results.Json(new { type = "about:blank", title = exception.Code, status = exception.Status, code = exception.Code }, statusCode: exception.Status, contentType: "application/problem+json");
        }
        catch (LibraryCommandRefusal exception)
        {
            return Results.Json(new { type = "about:blank", title = exception.Code, status = exception.Status, code = exception.Code }, statusCode: exception.Status, contentType: "application/problem+json");
        }
    }
}
