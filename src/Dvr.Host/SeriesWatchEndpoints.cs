namespace Dvr.Host;

internal static class SeriesWatchEndpoints
{
    private static string Owner(HttpContext context) => ((SessionAuth)context.Items[typeof(SessionAuth)]!).UserId;
    private static IResult Read(Func<object> action)
    {
        try {return Results.Ok(action());}
        catch(FindException e){return Results.Json(new {code=e.Code},statusCode:e.Status);}
    }
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/series-watch",(HttpContext ctx,SeriesWatch watch)=>Read(()=>new {items=watch.List(Owner(ctx))}));
        api.MapPost("/series-watch",async (HttpContext ctx,FollowSeries req,SeriesWatch watch,ILogger<SeriesWatch> logger,CancellationToken ct)=>
        {
            try
            {
                var rule=watch.Follow(Owner(ctx),req);
                // Book what is coming up right away. If that doesn't work, the next round does it.
                try { await watch.CheckAsync(Owner(ctx),rule.Id,ct); }
                catch(Exception e) when(e is not OperationCanceledException) { logger.LogWarning("First check of a followed show failed {Type}",e.GetType().Name); }
                return Results.Ok(watch.List(Owner(ctx)).Single(x=>x.Id==rule.Id));
            }
            catch(FindException e){return Results.Json(new {code=e.Code},statusCode:e.Status);}
        });
        api.MapDelete("/series-watch/{id}",(string id,bool? cancelBooked,HttpContext ctx,SeriesWatch watch)=>Read(()=>watch.Remove(Owner(ctx),id,cancelBooked==true)));
        api.MapPut("/series-watch/{id}",(string id,HttpContext ctx,EditSubscription req,SeriesWatch watch)=>Read(()=>watch.Edit(Owner(ctx),id,req)));
        api.MapGet("/series-watch/{id}/airings",(string id,long? after,string? afterId,HttpContext ctx,SeriesWatch watch)=>Read(()=>
        {
            var rows=watch.Matches(Owner(ctx),id,after??0,afterId??"");
            return new {items=rows.Take(20),hasMore=rows.Count>20};
        }));
        api.MapPost("/series-watch/{id}/check",async (string id,HttpContext ctx,SeriesWatch watch,CancellationToken ct)=>
        {
            try {await watch.CheckAsync(Owner(ctx),id,ct);return Results.Ok(new {checkedNow=true});}
            catch(FindException e){return Results.Json(new {code=e.Code},statusCode:e.Status);}
        });
    }
}
