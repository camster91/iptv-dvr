namespace Dvr.Host;

// The automatic helpers the owner can switch on and off. Kept in the database, so a change needs no restart.
internal static class Helpers
{
    internal const string Redo = "redo", Clock = "clock", Sonarr = "sonarr", Shrink = "shrink", Daily = "daily", Chapters = "chapters";
    // Anything that changes another program, or works the computer hard, waits for the owner to switch it on.
    private static readonly Dictionary<string, bool> Defaults = new(StringComparer.Ordinal)
        { [Redo] = true, [Clock] = true, [Sonarr] = false, [Shrink] = false, [Daily] = true, [Chapters] = false };

    internal static void Initialize(NativeSqlite db) => db.Execute("CREATE TABLE IF NOT EXISTS helper_settings(key TEXT PRIMARY KEY,enabled INTEGER NOT NULL)");

    internal static bool On(DvrStore store, string key) =>
        store.Db.Scalar<long?>("SELECT enabled FROM helper_settings WHERE key=?", key) is { } saved ? saved == 1 : Defaults[key];

    internal static object Report(DvrStore store) => Defaults.Keys.ToDictionary(key => key, key => On(store, key));

    internal static object Set(DvrStore store, string key, bool enabled)
    {
        if (!Defaults.ContainsKey(key)) throw new FindException(404, "helper-not-found");
        store.Db.Execute("INSERT INTO helper_settings(key,enabled) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET enabled=excluded.enabled", key, enabled);
        return Report(store);
    }
}

internal sealed record HelperChoice(bool Enabled);

internal static class HelperEndpoints
{
    internal static void MapHelpers(this RouteGroupBuilder api)
    {
        api.MapGet("/helpers", (DvrStore store) => ChannelToolsEndpoints.Reply(() => Helpers.Report(store)));
        api.MapPut("/helpers/{key}", (string key, HelperChoice body, DvrStore store) => ChannelToolsEndpoints.Reply(() => Helpers.Set(store, key, body.Enabled)));
        api.MapGet("/cleanup/originals", (DvrStore store, IConfiguration config) => ChannelToolsEndpoints.Reply(() => ShrinkWorker.Originals(store, config["Dvr:PlexExportRoot"])));
        api.MapPost("/cleanup/originals/{id}/delete", (string id, DvrStore store, IConfiguration config) => ChannelToolsEndpoints.Reply(() => ShrinkWorker.Remove(store, config["Dvr:PlexExportRoot"], id)));
        api.MapGet("/cleanup/leftovers", (DvrStore store) => ChannelToolsEndpoints.Reply(() => RestoreLeftovers.List(store)));
        api.MapPost("/cleanup/leftovers/{id}/delete", (string id, DvrStore store) => ChannelToolsEndpoints.Reply(() => RestoreLeftovers.Remove(store, id)));
        api.MapGet("/health/care", (DvrStore store) => ChannelToolsEndpoints.Reply(() => NightlyCare.Report(store)));
        api.MapGet("/find/airings/{airingId}/other-showings", (string airingId, DvrStore store) => ChannelToolsEndpoints.Reply(() => ClashFixer.Report(store, airingId)));
        OwnBackups.Map(api);
        AppUpdate.Map(api);
        api.MapGet("/health/everything", (DvrStore store, StorageGate storage, IConfiguration config, CancellationToken ct) =>
            ChannelToolsEndpoints.ReplyAsync(() => EverythingOk.Read(store, storage, config, ct)));
        api.MapGet("/ad-settings", (DvrStore store) => ChannelToolsEndpoints.Reply(() => CommercialTuning.Report(store)));
        api.MapGet("/station-clocks", (DvrStore store) => ChannelToolsEndpoints.Reply(() => ShowClock.Report(store)));
        api.MapGet("/recording-checks", (DvrStore store) => ChannelToolsEndpoints.Reply(() => ShowCheck.Report(store)));
        api.MapPost("/recording-checks/{id}/dismiss", (string id, DvrStore store) => ChannelToolsEndpoints.Reply(() => ShowCheck.Dismiss(store, id)));
        api.MapGet("/backup-guides", (DvrStore store) => ChannelToolsEndpoints.Reply(() => BackupGuides.Report(store)));
        api.MapPost("/backup-guides", (BackupGuideRequest body, DvrStore store, CancellationToken ct) =>
            ChannelToolsEndpoints.ReplyAsync(() => BackupGuides.AddAsync(store, body, ProviderFeed.Fixture, ct)));
        api.MapDelete("/backup-guides/{id}", (string id, DvrStore store, CancellationToken ct) => ChannelToolsEndpoints.ReplyAsync(() => BackupGuides.RemoveAsync(store, id, ct)));
        api.MapGet("/backup-provider", (DvrStore store) => ChannelToolsEndpoints.Reply(() => BackupProvider.Report(store)));
        api.MapPut("/backup-provider", (BackupProviderRequest body, DvrStore store) => ChannelToolsEndpoints.Reply(() => BackupProvider.Save(store, body, ProviderFeed.Fixture)));
        api.MapDelete("/backup-provider", (DvrStore store) => ChannelToolsEndpoints.Reply(() => BackupProvider.Remove(store)));
        api.MapGet("/history", (DvrStore store) => ChannelToolsEndpoints.Reply(() =>
            new { days = History.Days, items = History.List(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }));
        api.MapPost("/alerts/test", (DvrStore store, IConfiguration config, CancellationToken ct) => ChannelToolsEndpoints.ReplyAsync(async () =>
            new { problem = await Alerts.Send(Alerts.To(store, config), "\ud83d\udcfa This is a test from your DVR. Alerts work.", null, ct) }));
        api.MapGet("/health/warnings", (DvrStore store) => ChannelToolsEndpoints.Reply(() =>
            new { warnings = HealthWarnings.List(store, DateTimeOffset.UtcNow).Select(w => new { key = w.Key, urgent = w.Urgent, text = w.Text }) }));
    }
}
