namespace Dvr.Host;

internal sealed record PlexChoice(string? Choice);

internal static class ChannelToolsEndpoints
{
    internal static void MapChannelTools(this RouteGroupBuilder api)
    {
        api.MapGet("/streams", (StreamBoard board) => Reply(board.Report));
        api.MapGet("/plex-channels", (PlexChannels channels) => Reply(channels.Report));
        api.MapPut("/plex-channels/{guideId}", (string guideId, PlexChoice body, PlexChannels channels) =>
            Reply(() => body.Choice is not ("add" or "remove" or "auto") ? throw new FindException(422, "plex-channel-choice-invalid") :
                channels.Pick(guideId, body.Choice == "auto" ? null : body.Choice) ? new { saved = true } : throw new FindException(409, "plex-channel-has-no-guide")));
        api.MapGet("/feed-scan", (DvrStore store, PlexChannels channels) => Reply(() => FeedScan.Report(store, channels.List())));
        api.MapPost("/feed-scan", (DvrStore store) => { FeedScan.Start(store, byHand: true); return Results.Ok(new { started = true }); });
        api.MapGet("/guide/matches", (DvrStore store) => Reply(() => GuideMatch.Review(store)));
        api.MapPost("/guide/matches/accept-sure", (DvrStore store, CancellationToken ct) =>
            ReplyAsync(async () => new { accepted = await GuideMatch.AcceptSureAsync(store, ct) }));
        api.MapPut("/guide/matches/{channelId}", (string channelId, GuideMatchRequest request, DvrStore store, CancellationToken ct) =>
            ReplyAsync(async () => new { applied = await GuideMatch.AcceptAsync(store, channelId, request.GuideKey, ct) }));
        api.MapPost("/guide/matches/{channelId}/dismiss", (string channelId, DvrStore store, CancellationToken ct) =>
            ReplyAsync(async () => { await GuideMatch.DismissAsync(store, channelId, ct); return new { dismissed = true }; }));
        api.MapDelete("/guide/matches/{channelId}", (string channelId, DvrStore store, CancellationToken ct) =>
            ReplyAsync(async () => { await GuideMatch.UndoAsync(store, channelId, ct); return new { undone = true }; }));
        api.MapPost("/channels/{channelId}/time-blocks", (string channelId, TimeBlockRequest request, DvrStore store, CancellationToken ct) =>
            ReplyAsync(async () => new { airingId = await TimeBlocks.OpenAsync(store, channelId, request.StartUtcMs, ct) }));
    }

    internal static IResult Reply<T>(Func<T> action)
    {
        try { return Results.Ok(action()); }
        catch (FindException exception) { return Refused(exception); }
    }

    internal static async Task<IResult> ReplyAsync<T>(Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (FindException exception) { return Refused(exception); }
    }

    private static IResult Refused(FindException exception) =>
        Results.Json(new { type = "about:blank", title = exception.Code, status = exception.Status, code = exception.Code }, statusCode: exception.Status);
}
