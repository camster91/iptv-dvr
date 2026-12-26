using System.ComponentModel;

namespace Dvr.Host;

// Puts a better version of a recording into Plex under the same file name, so Plex keeps the same item: the ad-free
// copy once it is ready, or later a smaller one. The file it replaces is moved aside first. For an ad-free copy it was
// only a duplicate of the full recording the DVR keeps, so it goes once that recording is proven to be there.
internal sealed partial class PlexExportWorker
{
    internal const string Cut = "cut", Shrunk = "shrunk", AsideFolder = ".dvr-originals";
    // Plex only looks at video file names, and never inside a folder whose name starts with a dot.
    private const string AsideEnding = ".original";
    private readonly HashSet<string> keptAside = [];

    internal static void InitializeSwaps(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS plex_swaps(recording_id TEXT NOT NULL,kind TEXT NOT NULL,state TEXT NOT NULL,root_volume TEXT NOT NULL,root_id TEXT NOT NULL,
          stage TEXT NOT NULL,file_volume TEXT NOT NULL,file_id TEXT NOT NULL,bytes INTEGER NOT NULL,sha256 TEXT,
          aside TEXT,old_volume TEXT,old_file_id TEXT,old_bytes INTEGER,old_sha256 TEXT,at_ms INTEGER NOT NULL,PRIMARY KEY(recording_id,kind));
        """);

    private async Task SwapAsync(PlexFolder folder, CancellationToken ct)
    {
        foreach (var row in store.Db.Query("SELECT * FROM plex_swaps WHERE state IN ('copying','staged','moving') OR (state='done' AND kind='cut' AND aside IS NOT NULL) ORDER BY at_ms"))
        {
            ct.ThrowIfCancellationRequested();
            if (row["root_volume"] as string != folder.Identity.Volume || row["root_id"] as string != folder.Identity.FileId) continue;
            try
            {
                if (row["state"] is "copying") { if (row["kind"] is Cut) Drop(folder, row, null); }
                else if (row["state"] is "done") await ReleaseDuplicateAsync(folder, row, ct);
                else if (Exchange(folder, row) && row["kind"] is Cut)
                    await ReleaseDuplicateAsync(folder, store.Db.Query("SELECT * FROM plex_swaps WHERE recording_id=? AND kind='cut'", row["recording_id"]).Single(), ct);
            }
            // Most often someone is watching the file. It is swapped once they are done.
            catch (Exception ex) when (IsFileFailure(ex)) { logger.LogDebug("A Plex file will be swapped later ({Reason}).", ex.GetType().Name); }
        }
        foreach (var row in store.Db.Query("""
            SELECT p.recording_id,e.relative_path,e.file_volume,e.file_id,e.byte_length FROM plex_exports p JOIN recordings r ON r.id=p.recording_id
            JOIN commercial_exports e ON e.recording_id=p.recording_id AND e.state='published' AND e.play_tested=1
            WHERE p.state='delivered' AND p.commercial_free=0 AND r.deletion_state='none' AND NOT EXISTS(SELECT 1 FROM plex_swaps s WHERE s.recording_id=p.recording_id)
            ORDER BY p.delivered_ms
            """))
        {
            ct.ThrowIfCancellationRequested();
            var id = (string)row["recording_id"]!;
            try
            {
                if (RecordingContentReview.HoldExport(store, id, ct) || row["byte_length"] is not long length || length <= 0) continue;
                if (Current(folder, id) is null) { Note(folder, id, Cut, "gone"); continue; } // Removed in Plex: it doesn't come back.
                using var source = OwnedFileDeletion.OpenVerifiedRead(Path.Combine(store.MediaRoot, "Other", MediaName((string)row["relative_path"]!)),
                    new((string)row["file_volume"]!, (string)row["file_id"]!), length);
                if (ExportHeadroom(folder) < length) continue;
                var stage = NewStage();
                using (var output = new FileStream(Path.Combine(folder.Root, stage), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
                {
                    BeginSwap(store, folder.Identity, id, Cut, stage, OwnedFileDeletion.ReadFile(output.Name), length);
                    var copied = await HashFinalAsync(source, output, folder, ct);
                    output.Flush(true);
                    output.Position = 0;
                    if (output.Length != length || !(await HashFinalAsync(output, null, folder, ct)).SequenceEqual(copied)) throw new IOException("plex-copy-verification-failed");
                    store.Db.Execute("UPDATE plex_swaps SET state='staged',sha256=? WHERE recording_id=? AND kind='cut'", Convert.ToHexString(copied), id);
                }
                var ready = store.Db.Query("SELECT * FROM plex_swaps WHERE recording_id=? AND kind='cut'", id).Single();
                if (Exchange(folder, ready)) await ReleaseDuplicateAsync(folder, store.Db.Query("SELECT * FROM plex_swaps WHERE recording_id=? AND kind='cut'", id).Single(), ct);
            }
            catch (Exception ex) when (IsFileFailure(ex)) { logger.LogWarning("The ad-free copy will be put in Plex later ({Reason}).", ex.GetType().Name); }
        }
    }

    internal static string NewStage() => ".dvr-" + Guid.NewGuid().ToString("N") + ".part";

    internal static void BeginSwap(DvrStore store, FileIdentity root, string id, string kind, string stage, FileIdentity file, long bytes) => store.Db.Execute("""
        INSERT INTO plex_swaps(recording_id,kind,state,root_volume,root_id,stage,file_volume,file_id,bytes,at_ms) VALUES(?,?,'copying',?,?,?,?,?,?,?)
        """, id, kind, root.Volume, root.FileId, stage, file.Volume, file.FileId, bytes, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    // The delivered file, when it is still the very one the DVR put there.
    internal static IReadOnlyDictionary<string, object?>? Current(DvrStore store, string root, FileIdentity rootId, string id)
    {
        var row = store.Db.Query("SELECT * FROM plex_exports WHERE recording_id=? AND state='delivered' AND root_volume=? AND root_id=?", id, rootId.Volume, rootId.FileId).SingleOrDefault();
        return row is not null && PlexNames.Valid((string)row["filename"]!, ".mkv") &&
            CleanupCandidates.PlexCopyExists(root, (string)row["filename"]!, (long)row["bytes"]!, new((string)row["file_volume"]!, (string)row["file_id"]!)) ? row : null;
    }

    private IReadOnlyDictionary<string, object?>? Current(PlexFolder folder, string id) => Current(store, folder.Root, folder.Identity, id);

    private void Note(PlexFolder folder, string id, string kind, string state) => store.Db.Execute(
        "INSERT OR REPLACE INTO plex_swaps(recording_id,kind,state,root_volume,root_id,stage,file_volume,file_id,bytes,at_ms) VALUES(?,?,?,?,?,'','','',0,?)",
        id, kind, state, folder.Identity.Volume, folder.Identity.FileId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static FileIdentity? Identity(string path)
    {
        try { return OwnedFileDeletion.ReadFile(path); }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { return null; }
    }

    // Two renames. Every state between them is written down first, so a power cut at any point is put right on the next pass.
    private bool Exchange(PlexFolder folder, IReadOnlyDictionary<string, object?> row)
    {
        string id = (string)row["recording_id"]!, kind = (string)row["kind"]!, stage = (string)row["stage"]!;
        if (!StageName(stage) || OwnedFileDeletion.ReadDirectory(folder.Root) != folder.Identity || RecordingContentReview.Held(store, id)) return false;
        var fresh = new FileIdentity((string)row["file_volume"]!, (string)row["file_id"]!);
        var staged = Path.Combine(folder.Root, stage);
        if (row["state"] is "staged")
        {
            if (Current(folder, id) is not { } now) { Drop(folder, row, "gone"); return false; }
            var name = Path.GetFileName((string)now["filename"]!);
            var aside = AsideFolder + "/" + name + AsideEnding;
            for (var n = 2; File.Exists(PlexNames.Full(folder.Root, aside)); n++) aside = $"{AsideFolder}/{name}.{n}{AsideEnding}";
            store.Db.Execute("UPDATE plex_swaps SET state='moving',aside=?,old_volume=?,old_file_id=?,old_bytes=?,old_sha256=? WHERE recording_id=? AND kind=? AND state='staged'",
                aside, now["file_volume"], now["file_id"], now["bytes"], now["sha256"], id, kind);
            row = store.Db.Query("SELECT * FROM plex_swaps WHERE recording_id=? AND kind=?", id, kind).Single();
        }
        var old = new FileIdentity((string)row["old_volume"]!, (string)row["old_file_id"]!);
        var place = PlexNames.Full(folder.Root, store.Db.Scalar<string>("SELECT filename FROM plex_exports WHERE recording_id=?", id)!);
        var kept = PlexNames.Full(folder.Root, (string)row["aside"]!);
        if (Identity(place) == old)
        {
            if (Identity(staged) != fresh || new FileInfo(staged).Length != (long)row["bytes"]!) { Drop(folder, row, "failed"); return false; }
            PlexNames.MakeFolders(folder.Root, (string)row["aside"]!);
            File.Move(place, kept, false);
        }
        if (Identity(place) is null)
        {
            if (Identity(staged) == fresh) File.Move(staged, place, false);
            else if (Identity(kept) == old) { File.Move(kept, place, false); Drop(folder, row, "failed"); return false; }
        }
        if (Identity(place) != fresh) { Drop(folder, row, "failed"); return false; } // Someone else's file now. Leave it.
        store.Db.Transaction(() =>
        {
            store.Db.Execute("UPDATE plex_exports SET file_volume=?,file_id=?,bytes=?,sha256=?,commercial_free=CASE WHEN ?='cut' THEN 1 ELSE commercial_free END WHERE recording_id=?",
                fresh.Volume, fresh.FileId, row["bytes"], row["sha256"], kind, id);
            store.Db.Execute("UPDATE plex_swaps SET state='done',at_ms=? WHERE recording_id=? AND kind=?", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id, kind);
        });
        return true;
    }

    // The full recording stays in the DVR's own folder. Only when it is there, byte for byte, does the second copy of it go.
    private async Task ReleaseDuplicateAsync(PlexFolder folder, IReadOnlyDictionary<string, object?> row, CancellationToken ct)
    {
        var id = (string)row["recording_id"]!;
        if (keptAside.Contains(id) || row["aside"] is not string aside) return;
        var original = store.Db.Query("""
            SELECT r.published_path,r.published_volume,r.published_file_id,f.byte_length FROM recordings r JOIN finalization_outputs f ON f.recording_id=r.id AND f.state='published'
            WHERE r.id=? AND r.deletion_state='none' AND r.published_path IS NOT NULL
            """, id).SingleOrDefault();
        var same = false;
        if (original is not null && row["old_sha256"] is string digest && original["byte_length"] is long length && length == (long)row["old_bytes"]!)
        {
            using var file = OwnedFileDeletion.OpenVerifiedRead(Path.Combine(store.MediaRoot, "Other", MediaName((string)original["published_path"]!)),
                new((string)original["published_volume"]!, (string)original["published_file_id"]!), length);
            same = Convert.ToHexString(await HashFinalAsync(file, null, folder, ct)) == digest;
        }
        if (!same) { keptAside.Add(id); return; } // This is the only full copy left. It stays.
        var old = new FileIdentity((string)row["old_volume"]!, (string)row["old_file_id"]!);
        if (Identity(PlexNames.Full(folder.Root, aside)) == old) OwnedFileDeletion.Delete(folder.Root, folder.Identity, aside, old);
        store.Db.Execute("UPDATE plex_swaps SET aside=NULL WHERE recording_id=? AND kind='cut'", id);
    }

    // Clears away the new copy this worker made itself. Without a state the swap starts over later.
    private void Drop(PlexFolder folder, IReadOnlyDictionary<string, object?> row, string? state)
    {
        var stage = (string)row["stage"]!;
        var fresh = new FileIdentity((string)row["file_volume"]!, (string)row["file_id"]!);
        if (StageName(stage) && Identity(Path.Combine(folder.Root, stage)) == fresh) OwnedFileDeletion.Delete(folder.Root, folder.Identity, stage, fresh);
        if (state is null) store.Db.Execute("DELETE FROM plex_swaps WHERE recording_id=? AND kind=?", row["recording_id"], row["kind"]);
        else store.Db.Execute("UPDATE plex_swaps SET state=? WHERE recording_id=? AND kind=?", state, row["recording_id"], row["kind"]);
    }

    // For the worker that makes files smaller: the same folder, the same room and the same clean-up.
    internal (string Root, FileIdentity Identity)? Place() => Destination() is { } folder ? (folder.Root, folder.Identity) : null;
    internal long Room() => Destination() is { } folder ? ExportHeadroom(folder) : 0;
    internal void DropStage(IReadOnlyDictionary<string, object?> row, string? state) { if (Destination() is { } folder) Drop(folder, row, state); }

    private static bool StageName(string stage) => stage.Length == 42 && stage.StartsWith(".dvr-", StringComparison.Ordinal) &&
        stage.EndsWith(".part", StringComparison.Ordinal) && Guid.TryParseExact(stage[5..^5], "N", out _);
}
