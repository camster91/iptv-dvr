namespace Dvr.Host;

internal static class CaptureSpool
{
    internal static void Assign(DvrStore store, string recordingId)
    {
        if (store.NewCaptureSpool is not { } configured) return;
        var root = ConfiguredPath(store, configured);
        try
        {
            var identity = OwnedFileDeletion.ReadDirectory(root);
            store.Db.Execute("INSERT INTO capture_spools VALUES(?,?,?,?,?)",recordingId,root,identity.Volume,identity.FileId,store.SpoolLimit);
        }
        catch (Exception ex) when (Unavailable(ex)) { throw new ScheduleException("capture-spool-unavailable"); }
    }

    internal static string ConfiguredPath(DvrStore store,string configured)
    {
        if (!Path.IsPathFullyQualified(configured)) throw new ScheduleException("capture-spool-invalid");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
        var state = Path.TrimEndingDirectorySeparator(store.StateRoot) + Path.DirectorySeparatorChar;
        var spool = root + Path.DirectorySeparatorChar;
        if (store.SpoolLimit <= 0 || !Volumes.Fixed(root) || Volumes.IsRoot(root) || Volumes.Same(root,store.MediaRoot) ||
            state.StartsWith(spool,StringComparison.OrdinalIgnoreCase) || spool.StartsWith(state,StringComparison.OrdinalIgnoreCase))
            throw new ScheduleException("capture-spool-invalid");
        return root;
    }

    internal static IReadOnlyDictionary<string,object?>? Find(DvrStore store,string id) =>
        store.Db.Query("SELECT path,volume,file_id,quota FROM capture_spools WHERE recording_id=?",id).SingleOrDefault();

    internal static string Root(DvrStore store,string recordingId)
    {
        var spool = Find(store,recordingId);
        return spool is null ? store.MediaRoot : Verify(spool);
    }

    internal static string Verify(IReadOnlyDictionary<string,object?> spool)
    {
        var path = (string)spool["path"]!;
        if (OwnedFileDeletion.ReadDirectory(path) != new FileIdentity((string)spool["volume"]!,(string)spool["file_id"]!))
            throw new IOException("capture-spool-replaced");
        return path;
    }

    internal static bool Unavailable(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception;
}
