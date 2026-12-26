namespace Dvr.Host;

// Key changes when the owner should hear about it again, for example when an expiry date gets closer.
internal sealed record HealthWarning(string Key, bool Urgent, string Text);

// Everything the DVR can see going wrong before it costs a recording, in one list. The app shows it,
// the weekly note repeats it, and each new entry is sent as an alert once.
internal static class HealthWarnings
{
    internal static void Initialize(NativeSqlite db) =>
        db.Execute("CREATE TABLE IF NOT EXISTS warning_notices(key TEXT PRIMARY KEY,first_ms INTEGER NOT NULL,sent_ms INTEGER)");

    internal static IReadOnlyList<HealthWarning> List(DvrStore store, DateTimeOffset now) =>
        new[] { StartUp.PlexPortTaken is { } port ? [new HealthWarning($"plex-port-{port}", false, $"Another program is using port {port}, so the DVR's channels are missing in Plex. Close that program or choose another port in Settings, then restart the DVR. Recording goes on as usual.")] : [], MediaTools.RecorderMissing ? [new HealthWarning("recorder-missing", true, "ffmpeg isn't on this computer, so nothing can be recorded. Install it and restart the DVR.")] : [], ProviderWatch.Warnings(store, now), BackupGuides.Warnings(store, now), BackupProvider.Warnings(store, now), NightlyCare.Warnings(store, now), OwnBackups.Warnings(store, now), UpdateSwap.Warnings(store.StateRoot, now) }
            .SelectMany(x => x).OrderByDescending(x => x.Urgent).ToArray();

    // Remembers what is wrong now, forgets what is fixed, and returns what hasn't been sent yet.
    internal static IReadOnlyList<HealthWarning> Unsent(DvrStore store, IReadOnlyList<HealthWarning> current, long nowMs) => store.Db.Transaction(() =>
    {
        var keys = current.Select(w => w.Key).ToHashSet(StringComparer.Ordinal);
        // A problem that comes and goes is one message a day, not one an hour.
        foreach (var row in store.Db.Query("SELECT key FROM warning_notices WHERE COALESCE(sent_ms,first_ms)<?", nowMs - 86_400_000))
            if (!keys.Contains((string)row["key"]!)) store.Db.Execute("DELETE FROM warning_notices WHERE key=?", row["key"]);
        foreach (var warning in current) store.Db.Execute("INSERT OR IGNORE INTO warning_notices(key,first_ms) VALUES(?,?)", warning.Key, nowMs);
        var sent = store.Db.Query("SELECT key FROM warning_notices WHERE sent_ms IS NOT NULL").Select(r => (string)r["key"]!).ToHashSet(StringComparer.Ordinal);
        return current.Where(w => !sent.Contains(w.Key)).ToArray();
    });

    internal static void Sent(DvrStore store, IEnumerable<HealthWarning> warnings, long nowMs)
    {
        foreach (var warning in warnings) store.Db.Execute("UPDATE warning_notices SET sent_ms=? WHERE key=?", nowMs, warning.Key);
    }
}
