using System.ComponentModel;

namespace Dvr.Host;

// "Keep the last 5" for a followed show. The oldest recordings go once there are more, together with the copy the DVR
// put in the Plex folder. A recording marked Keep never counts and is never deleted.
internal static class KeepLast
{
    internal const int Most = 100;

    internal static IReadOnlyList<string> TooMany(DvrStore store) => store.Db.Query("SELECT title_fold,MAX(keep_last) AS keep FROM series_subscriptions WHERE keep_last>0 GROUP BY title_fold")
        .SelectMany(rule => store.Db.Query("""
            SELECT r.id FROM recordings r JOIN jobs j ON j.id=r.job_id
            WHERE dvr_fold(r.title)=? AND r.status IN ('complete','partial') AND r.has_media=1 AND r.keep_flag=0 AND r.deletion_state IN ('none','failed')
            ORDER BY j.start_ms DESC,r.id LIMIT 200 OFFSET ?
            """, rule["title_fold"], rule["keep"])).Select(r => (string)r["id"]!).ToArray();

    internal static void Run(DvrStore store, RetentionService retention, string? plexFolder, CancellationToken ct)
    {
        foreach (var id in TooMany(store))
        {
            ct.ThrowIfCancellationRequested();
            // Plex may be playing it. Then it waits for the next round.
            if (RemovePlexCopy(store, plexFolder, id)) retention.Remove(id, keepWins: true);
        }
    }

    // Only the very file the DVR delivered. One that was moved or replaced is somebody else's.
    private static bool RemovePlexCopy(DvrStore store, string? plexFolder, string id)
    {
        if (string.IsNullOrEmpty(plexFolder) || store.Db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='plex_exports'") == 0) return true;
        if (store.Db.Query("SELECT filename,file_volume,file_id FROM plex_exports WHERE recording_id=? AND state='delivered'", id).SingleOrDefault() is not { } copy) return true;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plexFolder));
        var name = (string)copy["filename"]!;
        var mine = new FileIdentity((string)copy["file_volume"]!, (string)copy["file_id"]!);
        try
        {
            if (!PlexNames.Valid(name, Path.GetExtension(name)) || OwnedFileDeletion.ReadFile(PlexNames.Full(root, name)) != mine) return true;
            OwnedFileDeletion.Delete(root, OwnedFileDeletion.ReadDirectory(root), name, mine);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { return true; } // already gone
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { return false; }
    }
}
