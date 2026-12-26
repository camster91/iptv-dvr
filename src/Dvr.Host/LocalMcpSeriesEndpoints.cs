using System.Text.Json;

namespace Dvr.Host;

// Machine series rules for the bound actor. GET lists rules; POST follows the
// exact airing/feed title and switches it to automatic recording.
internal static class LocalMcpSeriesEndpoints
{
    private const string Root = "/api/local-mcp/v1/control/series";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    internal static async Task<bool> TryHandleAsync(HttpContext context, DvrStore store, MachineControlActor actor)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "";
        if (!path.Equals(Root, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            if (path != Root || request.PathBase.HasValue) throw new FindException(422, "machine-control-target-invalid");
            var watch = context.RequestServices.GetRequiredService<SeriesWatch>();
            object result;
            if (request.Method == "GET")
            {
                if (request.Query.Count != 1 || request.Query["expectedActorUserId"].ToString() != actor.UserId)
                    throw new FindException(409, "machine-actor-changed");
                actor.RequireCurrent(store);
                result = new { items = watch.List(actor.UserId) };
            }
            else if (request.Method == "POST")
            {
                if (request.QueryString.HasValue) throw new FindException(422, "machine-control-target-invalid");
                Command? command;
                try { command = await JsonSerializer.DeserializeAsync<Command>(request.Body, WebJson, context.RequestAborted); }
                catch (JsonException) { throw new FindException(422, "machine-control-body-invalid"); }
                if (command is null || !LocalMcpControlService.LiteralId(command.AiringId) || !LocalMcpControlService.LiteralId(command.FeedId)
                    || command.PrePaddingSeconds is < 0 or > 3600 || command.PostPaddingSeconds is < 0 or > 3600)
                    throw new FindException(422, "machine-control-body-invalid");
                if (command.ExpectedActorUserId != actor.UserId) throw new FindException(409, "machine-actor-changed");
                actor.RequireCurrent(store);
                var rule = watch.Follow(actor.UserId, new FollowSeries(command.AiringId, command.FeedId));
                if (rule.Mode != "auto" || rule.PrePaddingSeconds != command.PrePaddingSeconds || rule.PostPaddingSeconds != command.PostPaddingSeconds)
                    rule = watch.Edit(actor.UserId, rule.Id, new EditSubscription("auto", rule.Version,
                        command.PrePaddingSeconds, command.PostPaddingSeconds, rule.KeepLast, rule.NewOnly, rule.Favourite));
                try { await watch.CheckAsync(actor.UserId, rule.Id, context.RequestAborted); }
                catch (Exception error) when (error is not OperationCanceledException) { }
                result = rule;
            }
            else throw new FindException(405, "machine-method-not-allowed");
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(result, WebJson), CancellationToken.None);
            return true;
        }
        catch (FindException error) { await LocalMcpAuthentication.Error(context, error.Status, error.Code); return true; }
    }

    private sealed record Command(string ExpectedActorUserId, string AiringId, string FeedId, int PrePaddingSeconds, int PostPaddingSeconds);
}
