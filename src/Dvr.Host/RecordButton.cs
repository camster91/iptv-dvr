namespace Dvr.Host;

// Everything but the show itself is optional: the DVR picks the channel copy and the extra time.
internal sealed record RecordRequest(string AiringId, string? FeedId = null, int? MinutesBefore = null, int? MinutesAfter = null, string? InsteadOf = null);
internal sealed record StandingBooking(string Id, string Title, long StartMs, long EndMs);

// The Record button. One call that checks, picks and books. Pressing it twice is the same as pressing it once.
internal static class RecordButton
{
    internal static void MapRecordButton(this RouteGroupBuilder api)
    {
        api.MapPost("/record", async (RecordRequest request, HttpContext ctx, DvrStore store, RecordingReadinessService readiness, RecordingIntentService intents, CancellationToken ct) =>
        {
            try { return Results.Ok(await PressAsync(store, readiness, intents, ((SessionAuth)ctx.Items[typeof(SessionAuth)]!).UserId, request, ct)); }
            catch (FindException refusal) { return Results.Json(new { code = refusal.Code }, statusCode: refusal.Status); }
        });
        api.MapGet("/find/airings/{airingId}/in-the-way", (string airingId, int? minutesBefore, int? minutesAfter, DvrStore store) =>
            ChannelToolsEndpoints.Reply(() => new { items = InTheWay(store, airingId, minutesBefore, minutesAfter) }));
        // What the guide and the search results mark as booked.
        api.MapGet("/booked", (DvrStore store) => new
        {
            items = store.Db.Query("""
                SELECT j.id,p.airing_id,j.state FROM jobs j JOIN programmes p ON p.id=j.programme_id
                WHERE j.state IN ('scheduled','recording') AND p.airing_id IS NOT NULL ORDER BY j.start_ms LIMIT 5000
                """).Select(r => new { id = r["id"], airingId = r["airing_id"], state = r["state"] })
        });
    }

    internal static async Task<object> PressAsync(DvrStore store, RecordingReadinessService readiness, RecordingIntentService intents, string userId, RecordRequest request, CancellationToken ct)
    {
        Allowed(request.MinutesBefore, request.MinutesAfter);
        if (Booked(store, request.AiringId) is { } already) return already;
        var show = Shown(store, request.AiringId, request.MinutesBefore, request.MinutesAfter);
        var feed = request.FeedId ?? FeedCaptureHistory.Primary(store, request.AiringId)?["id"] as string ?? throw new FindException(409, "recording-selection-not-found");
        // The guide can change between looking and booking. Then it's looked up once more.
        for (var tries = 0; ; tries++)
        {
            RecordingReadinessDto review;
            try { review = readiness.Review(new RecordingReadinessRequest(request.AiringId, feed, show.Before, show.After, true, true, true), ct); }
            catch (RecordingReadinessException refusal) { throw new FindException(refusal.Status, refusal.Code); }
            var other = review.Blockers.FirstOrDefault(x => request.InsteadOf is null || x is not (BookingLimits.TooMany or BookingLimits.TooManyCourt));
            if (other is not null) throw new FindException(409, other);
            var intent = new RecordingIntentRequest(Guid.NewGuid().ToString("D"), request.AiringId, feed, review.CatalogueVersion, review.SettingsVersion, true, true, true, show.Before, show.After);
            // Both happen in one step, so a show that can't be booked after all doesn't cost the other one its place.
            var reply = request.InsteadOf is not { } standing ? await intents.CommitAsync(userId, intent, ct) : await intents.CommitSubscriptionAsync(userId, intent, () =>
            {
                if (show.Fits(store, null)) return true;
                if (!InTheWay(store, show).Any(x => x.Id == standing)) throw new FindException(409, "booking-not-in-the-way");
                SeriesWatch.TakeOut(store, standing);
                return true;
            }, ct);
            if (Booked(store, request.AiringId) is { } done) return done;
            using var problem = System.Text.Json.JsonDocument.Parse(reply.Payload);
            var code = problem.RootElement.TryGetProperty("code", out var given) ? given.GetString()! : "recording-intent-unavailable";
            if (code != "recording-review-stale" || tries == 2) throw new FindException(409, code);
        }
    }

    private sealed record Wanted(string Title, long StartMs, long EndMs, int Before, int After)
    {
        internal bool Fits(DvrStore store, string? without) => ExtraTime.Fit(store.Db, Title, StartMs - Before * 1000L, EndMs + After * 1000L, StartMs, EndMs, without).Refused is null;
    }

    private static void Allowed(params int?[] minutes)
    {
        if (minutes.Any(x => x is < 0 or > ExtraTime.MostMinutes)) throw new FindException(422, "recording-times-invalid");
    }

    private static Wanted Shown(DvrStore store, string airing, int? minutesBefore, int? minutesAfter)
    {
        Allowed(minutesBefore, minutesAfter);
        var show = store.Db.Query("SELECT title,start_ms,end_ms FROM guide_airings WHERE id=? AND current=1", airing).SingleOrDefault() ?? throw new FindException(404, "recording-selection-not-found");
        var (before, after) = ExtraTime.Seconds(store); var title = (string)show["title"]!;
        // A show that ran late before gets the time it needed then, unless the owner picked a time.
        return new(title, (long)show["start_ms"]!, (long)show["end_ms"]!, minutesBefore * 60 ?? before, minutesAfter * 60 ?? Math.Max(after, SmartPadding.Suggest(store, title).Seconds));
    }

    // The bookings that leave enough room when one of them goes, so the owner can say which show matters more.
    // Never one that is recording or just about to.
    internal static IReadOnlyList<StandingBooking> InTheWay(DvrStore store, string airing, int? minutesBefore, int? minutesAfter) =>
        InTheWay(store, Shown(store, airing, minutesBefore, minutesAfter));

    private static StandingBooking[] InTheWay(DvrStore store, Wanted show) => show.Fits(store, null) ? [] : store.Db.Query("""
        SELECT j.id,j.title,j.start_ms,j.end_ms FROM jobs j
        WHERE j.state='scheduled' AND j.start_ms>? AND j.start_ms<? AND j.end_ms>? AND NOT EXISTS(SELECT 1 FROM ingest_leases l WHERE l.job_id=j.id)
        ORDER BY j.start_ms,j.id
        """, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30_000, show.EndMs + show.After * 1000L, show.StartMs - show.Before * 1000L)
        .Select(r => new StandingBooking((string)r["id"]!, (string)r["title"]!, (long)r["start_ms"]!, (long)r["end_ms"]!)).Where(x => show.Fits(store, x.Id)).ToArray();

    private static object? Booked(DvrStore store, string airing) => store.Db.Query("""
        SELECT j.id,j.state,j.start_ms,j.end_ms,c.name FROM jobs j JOIN programmes p ON p.id=j.programme_id LEFT JOIN channels c ON c.id=j.channel_id
        WHERE p.airing_id=? AND j.state IN ('scheduled','recording') ORDER BY j.start_ms LIMIT 1
        """, airing).Select(r => (object)new { jobId = r["id"], state = r["state"], startMs = r["start_ms"], endMs = r["end_ms"], channel = r["name"] }).SingleOrDefault();
}
