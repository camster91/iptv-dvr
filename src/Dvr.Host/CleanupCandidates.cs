namespace Dvr.Host;

// Recordings watched in Plex whose copy is already delivered to Plex. Nothing is deleted
// automatically: this only lists them, and each delete needs its own approval.
// Deleting removes the DVR's copy only; the file in the Plex folder stays.
internal static class CleanupCandidates
{
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS plex_watched(recording_id TEXT PRIMARY KEY, view_count INTEGER NOT NULL, checked_ms INTEGER NOT NULL);
        """);

    internal static void NotePlexViews(DvrStore store, string recordingId, long views) => store.Db.Execute("""
        INSERT INTO plex_watched(recording_id,view_count,checked_ms) VALUES(?,?,?)
        ON CONFLICT(recording_id) DO UPDATE SET view_count=excluded.view_count,checked_ms=excluded.checked_ms
        """, recordingId, views, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static string Query(string extra) => """
        WITH media AS (
          SELECT r.id,r.title,r.finished_ms,r.keep_flag,
            (SELECT COALESCE(SUM(s.duration_seconds),0) FROM recording_segments s WHERE s.recording_id=r.id) AS seconds,
            (SELECT COALESCE(SUM(s.byte_length),0) FROM recording_segments s WHERE s.recording_id=r.id)
              + COALESCE((SELECT f.byte_length FROM finalization_outputs f WHERE f.recording_id=r.id AND f.state<>'deleted'),0) AS bytes,
            x.filename,x.bytes AS plex_bytes,x.file_volume,x.file_id,x.commercial_free AND NOT EXISTS(SELECT 1 FROM commercial_exports e WHERE e.recording_id=r.id AND e.marked=1) AS commercial_free,COALESCE(w.view_count,0) AS plex_views
          FROM recordings r JOIN plex_exports x ON x.recording_id=r.id AND x.state='delivered'
          LEFT JOIN plex_watched w ON w.recording_id=r.id
          WHERE r.status IN ('complete','partial') AND r.deletion_state='none' AND r.keep_flag=0 AND r.has_media=1
            AND NOT (x.commercial_free AND EXISTS(SELECT 1 FROM commercial_exports e WHERE e.recording_id=r.id AND e.play_tested<>1))
            AND NOT EXISTS(SELECT 1 FROM jobs j WHERE j.recording_id=r.id AND j.state IN ('recording','scheduled','finalizing'))
        )
        SELECT * FROM media WHERE plex_views>0
        """ + extra;

    private static bool ExportTablesExist(DvrStore store) =>
        store.Db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='plex_exports'") == 1;

    internal static IReadOnlyList<IReadOnlyDictionary<string, object?>> Find(DvrStore store, string? plexRoot) =>
        !ExportTablesExist(store) ? [] : store.Db.Query(Query(" ORDER BY finished_ms LIMIT 200"))
            .Where(row => PlexCopyExists(plexRoot, row)).ToArray();

    private static bool PlexCopyExists(string? root, IReadOnlyDictionary<string, object?> row) => PlexCopyExists(root,
        (string)row["filename"]!, (long)row["plex_bytes"]!, new((string)row["file_volume"]!, (string)row["file_id"]!));

    // The Plex copy must really be there before the DVR copy is offered for deletion: the very file the
    // DVR delivered, at its full size. A cut-short or replaced file with the same name doesn't count.
    internal static bool PlexCopyExists(string? root, string filename, long bytes, FileIdentity identity)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) return false;
        var full = Path.GetFullPath(Path.Combine(root, filename));
        return full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && bytes > 0 && IsDelivered(full, bytes, identity);
    }

    private static bool IsDelivered(string full, long bytes, FileIdentity identity)
    {
        try
        {
            using var stream = OwnedFileDeletion.OpenVerifiedRead(full, identity, bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    internal static object List(DvrStore store, string? plexRoot)
    {
        var items = Find(store, plexRoot).Select(r => new
        {
            id = (string)r["id"]!, title = (string)r["title"]!, finishedMs = r["finished_ms"], bytes = Convert.ToInt64(r["bytes"]),
            plexFile = (string)r["filename"]!,
            adsRemoved = (long)r["commercial_free"]! == 1
        }).ToArray();
        return new { items, totalBytes = items.Sum(i => i.bytes) };
    }

    internal static bool IsCandidate(DvrStore store, string? plexRoot, string id) =>
        ExportTablesExist(store) && store.Db.Query(Query(" AND id=?"), id)
            .Any(row => PlexCopyExists(plexRoot, row));
}
