namespace Dvr.Host;

// Puts the newest good nightly copy in the place of a damaged database. The damaged one is kept in the before-restore folder.
internal static class DamagedDatabase
{
    internal const string Nightly = "nightly:";

    // At the start, before the database opens. Without a copy nothing is touched, and the DVR says it can't start.
    internal static void ReplaceUnreadable(string state)
    {
        if (Unreadable(Path.Combine(state, "dvr.sqlite3"))) ReplaceNow(state);
    }

    // A copy was checked when it was made. Checking a big one again would take longer than Windows gives a service to start.
    internal static bool ReplaceNow(string state) => Prepare(state, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), check: false) && OwnBackups.Swap(state);

    // After the nightly check found damage. True when all is ready and a restart puts the copy in place.
    internal static bool Replace(DvrStore store, long now)
    {
        if (store.Db.Scalar<string>("SELECT error FROM database_care WHERE id=1") is not "damaged" || !QuietTime.Now(store, now)) return false;
        if (store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IN ('active','draining')") > 0) return false;
        // Damaged again so soon means the disk is failing. Going back again and again would only lose more.
        if (store.Db.Scalar<long?>("SELECT restored_ms FROM own_backups WHERE id=1") is { } last && last > now - 86_400_000) return false;
        return Prepare(store.StateRoot, now, check: true);
    }

    private static bool Prepare(string state, long now, bool check)
    {
        var folder = Path.Combine(state, "backups");
        if (!Directory.Exists(folder)) return false;
        return Directory.GetFiles(folder, "dvr-*.sqlite3").Select(path => (Path: path, Made: new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds()))
            .OrderByDescending(copy => copy.Made).Any(copy => OwnBackups.PrepareNightly(state, copy.Path, Nightly + copy.Made, now, check));
    }

    private static bool Unreadable(string path)
    {
        if (!File.Exists(path)) return false;
        // Cut to nothing by a power failure, it would open as a brand-new DVR.
        if (new FileInfo(path).Length == 0) return !File.Exists(path + "-wal") || new FileInfo(path + "-wal").Length == 0;
        try
        {
            using var db = new NativeSqlite(path);
            foreach (var table in new[] { "users", "settings", "jobs", "recordings", "sources" })
                if (db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?", table) == 1) db.Scalar<long>($"SELECT COUNT(*) FROM {table}");
            return false;
        }
        catch (NativeSqliteException ex) { return ex.Damaged; }
    }
}
