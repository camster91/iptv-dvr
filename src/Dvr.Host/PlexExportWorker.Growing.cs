using System.ComponentModel;

namespace Dvr.Host;

internal sealed partial class PlexExportWorker
{
    private const int SliceBytes = 2 * 1024 * 1024;
    private bool growingTableReady;

    internal Task UpdateGrowingFilesAsync(CancellationToken ct) =>
        Destination() is { } folder ? GrowAsync(folder,ct) : Task.CompletedTask;

    private async Task GrowAsync(PlexFolder folder, CancellationToken ct, long reservedForFinal = 0)
    {
        EnsureExportReceipts();
        if (!growingTableReady)
        {
            store.Db.Execute("""
                CREATE TABLE IF NOT EXISTS plex_growing_exports(
                  recording_id TEXT PRIMARY KEY, state TEXT NOT NULL, filename TEXT NOT NULL, stage TEXT NOT NULL,
                  root_volume TEXT NOT NULL,root_id TEXT NOT NULL,file_volume TEXT NOT NULL,file_id TEXT NOT NULL,
                  bytes INTEGER NOT NULL DEFAULT 0,epoch INTEGER NOT NULL DEFAULT -1,ordinal INTEGER NOT NULL DEFAULT -1,
                  segment_offset INTEGER NOT NULL DEFAULT 0);
                CREATE INDEX IF NOT EXISTS plex_growing_pending ON plex_growing_exports(state) WHERE state IN ('staged','live')
                """);
            growingTableReady = true;
        }
        foreach (var row in store.Db.Query("""
            SELECT x.* FROM plex_growing_exports x
            WHERE x.state IN ('staged','live') AND (
              EXISTS(SELECT 1 FROM plex_exports f WHERE f.recording_id=x.recording_id AND f.state='delivered') OR
              EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=x.recording_id
                AND v.reason IN ('wrong-programme','known-provider-slate')) OR
              NOT EXISTS(SELECT 1 FROM recordings r WHERE r.id=x.recording_id AND r.deletion_state='none'))
            """))
        {
            ct.ThrowIfCancellationRequested();
            if (!SameRoot(folder,row)) continue;
            try { Retire(folder,row); }
            catch (Exception ex) when (IsFileFailure(ex)) { logger.LogDebug("Plex temporary file retirement is waiting ({Reason}).",ex.GetType().Name); }
        }
        if (folder.Quota <= 0) return;
        var active = store.Db.Query("""
            SELECT r.id,r.title,r.job_id FROM ingest_leases l JOIN jobs j ON j.id=l.job_id
            JOIN recordings r ON r.id=j.recording_id AND r.job_id=j.id
            WHERE l.state IN ('active','draining','quarantine','lost') AND l.state='active'
              AND j.state='recording' AND r.status='growing' AND r.has_media=1 AND r.deletion_state='none'
              AND NOT EXISTS(SELECT 1 FROM recording_content_reviews v WHERE v.recording_id=r.id AND v.reason IN ('wrong-programme','known-provider-slate'))
              AND NOT EXISTS(SELECT 1 FROM plex_growing_exports x WHERE x.recording_id=r.id AND x.state NOT IN ('live','staged'))
            ORDER BY j.start_ms,r.id
            """);
        // Every recording gets its own preview. One that has to wait must not hold up the others.
        foreach (var recording in active)
        {
            if (recording["id"] is not string id || !Guid.TryParseExact(id,"N",out _)) continue;
            try { await GrowOneAsync(folder,recording,id,reservedForFinal,ct); }
            catch (Exception ex) when (IsFileFailure(ex)) { logger.LogDebug("A Plex preview is waiting ({Reason}).",ex.GetType().Name); }
        }
    }

    private async Task GrowOneAsync(PlexFolder folder,IReadOnlyDictionary<string,object?> active,string id,long reservedForFinal,CancellationToken ct)
    {
        long? headroom = null;
        // Each preview keeps room for its finished copy, so leave that room alone here.
        reservedForFinal = checked(reservedForFinal + store.Db.Scalar<long>(
            "SELECT COALESCE(SUM(bytes),0) FROM plex_growing_exports WHERE state IN ('staged','live') AND recording_id<>?",id));
        bool HasRoom(long committed,long addition)
        {
            // Measure library usage once per bounded pass. Check free disk reserve before each write.
            headroom ??= ExportHeadroom(folder);
            var required = checked(reservedForFinal + committed + 2*addition);
            return headroom.Value >= required && Volumes.FreeBytes(folder.Root)-folder.Reserve >= required;
        }
        // Up to 16 MiB per pass. Each slice is journaled only after its bytes have reached disk.
        for (var i=0; i<8; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = store.Db.Query("SELECT * FROM plex_growing_exports WHERE recording_id=?",id).SingleOrDefault();
            if (row is not null && (!SameRoot(folder,row) || row["state"] is not ("staged" or "live"))) return;
            if (RecordingContentReview.Held(store,id)) return;
            var epoch = row?["epoch"] as long? ?? -1;
            var ordinal = row?["ordinal"] as long? ?? -1;
            var offset = row?["segment_offset"] as long? ?? 0;
            var segment = store.Db.Query("""
                SELECT id,epoch,ordinal,byte_length,file_volume,file_id,relative_path FROM recording_segments
                WHERE recording_id=? AND (epoch,ordinal)>=(?,?) AND (epoch<>? OR ordinal<>? OR byte_length>?)
                ORDER BY epoch,ordinal LIMIT 1
                """,id,epoch,ordinal,epoch,ordinal,offset).SingleOrDefault();
            if (row is not null && row["state"] is "staged" && (long)row["bytes"]! > 0 &&
                store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM recording_segments WHERE recording_id=? AND epoch=? AND ordinal=? AND byte_length=?)",
                    id,epoch,ordinal,offset)==1)
            {
                PublishGrowing(folder,row,(long)row["bytes"]!);
                continue;
            }
            if (segment is null || segment["file_volume"] is not string || segment["file_id"] is not string ||
                segment["byte_length"] is not long length || length < 376 || length%188 != 0) return;
            var segmentEpoch = (long)segment["epoch"]!;
            var segmentOrdinal = (long)segment["ordinal"]!;
            // A fresh FFmpeg epoch may reset timestamps or change codecs. Leave the playable
            // prefix intact until the final MKV is available.
            if (epoch >= 0 && segmentEpoch != epoch) return;
            var position = segmentOrdinal == ordinal && segmentEpoch == epoch ? offset : 0;
            var bytes = (int)Math.Min(SliceBytes,length-position);
            var committed = row?["bytes"] as long? ?? 0;
            using var input = PlexRecordingTuner.OpenSegment(store,id,segment);
            if (position==0)
            {
                var head = new byte[189];
                await input.ReadExactlyAsync(head,ct);
                if (head[0]!=0x47 || head[188]!=0x47) return;
                input.Position=0;
            }
            if (row is null)
            {
                if (!HasRoom(0,bytes)) return;
                StartGrowing(folder,id,(string)active["job_id"]!);
                continue;
            }
            var path = PlexNames.Full(folder.Root,(string)row[row["state"] is "staged" ? "stage" : "filename"]!);
            if (row["state"] is "staged" && !File.Exists(path))
            {
                RecoverGrowingRename(folder,row);
                continue;
            }
            using var output = OpenGrowing(path,folder,row);
            if (output is null) return;
            if (output.Length < committed || output.Length > committed + bytes)
            {
                SetGrowingState(id,"collision");
                return;
            }
            var tail = checked((int)(output.Length-committed));
            input.Position = position;
            output.Position = committed;
            if (tail>0)
            {
                // Power loss between flush and journal update. Adopt only an exact prefix
                // of this verified segment. Never truncate another writer's changes.
                var pending = new byte[tail];
                await output.ReadExactlyAsync(pending,ct);
                var expected = new byte[tail];
                await input.ReadExactlyAsync(expected,ct);
                if (!pending.AsSpan().SequenceEqual(expected)) { SetGrowingState(id,"collision"); return; }
            }
            if (bytes>tail)
            {
                if (!HasRoom(committed+tail,bytes-tail)) return;
                var buffer = new byte[bytes-tail];
                await input.ReadExactlyAsync(buffer,ct);
                if (RecordingContentReview.Held(store,id)) return;
                await output.WriteAsync(buffer,ct);
                headroom -= bytes-tail;
            }
            output.Flush(true);
            store.Db.Execute("UPDATE plex_growing_exports SET bytes=?,epoch=?,ordinal=?,segment_offset=? WHERE recording_id=?",
                committed+bytes,segmentEpoch,segmentOrdinal,position+bytes,id);
            if (row["state"] is "staged" && position+bytes==length)
            {
                output.Dispose();
                PublishGrowing(folder,row,committed+bytes);
            }
        }
    }

    private long ExportHeadroom(PlexFolder f)
    {
        var room = Math.Min(Volumes.FreeBytes(f.Root)-f.Reserve,f.Quota-StorageGate.MeasureUsed(f.Root));
        return Overlaps(f.Root,store.MediaRoot) ? Math.Min(room,storage.Check().AdditionalCapacityBytes) : room;
    }

    private bool ReleaseRoomForFinal(PlexFolder folder,string id,long length,long capacity)
    {
        if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='plex_growing_exports')")==0) return false;
        var row=store.Db.Query("SELECT * FROM plex_growing_exports WHERE recording_id=? AND state IN ('staged','live')",id).SingleOrDefault();
        if (row is null || !SameRoot(folder,row) || capacity+(long)row["bytes"]!<length) return false;
        // A longer capture or a reduced quota can exhaust the room retained when the
        // preview grew. Retire only this recording's owned preview for the verified final.
        Retire(folder,row);
        return ExportHeadroom(folder)>=length;
    }

    private void StartGrowing(PlexFolder folder,string id,string jobId)
    {
        if (PlexPath(id,jobId," (Recording).ts") is not { } name) return;
        var stage = ".dvr-growing-" + Guid.NewGuid().ToString("N") + ".part";
        var path = Path.Combine(folder.Root,stage);
        if (OwnedFileDeletion.ReadDirectory(folder.Root)!=folder.Identity) return;
        using var file = new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read);
        var identity = OwnedFileDeletion.VerifyOpenFile(file,path);
        store.Db.Execute("""
            INSERT INTO plex_growing_exports(recording_id,state,filename,stage,root_volume,root_id,file_volume,file_id)
            VALUES(?,'staged',?,?,?,?,?,?)
            """,id,name,stage,folder.Identity.Volume,folder.Identity.FileId,identity.Volume,identity.FileId);
    }

    private static bool SameRoot(PlexFolder folder,IReadOnlyDictionary<string,object?> row)
    {
        var stage = (string)row["stage"]!;
        var filename = (string)row["filename"]!;
        return row["root_volume"] as string == folder.Identity.Volume && row["root_id"] as string == folder.Identity.FileId &&
            PlexNames.Valid(filename," (Recording).ts") &&
            stage.Length==50 && stage.StartsWith(".dvr-growing-",StringComparison.Ordinal) && stage.EndsWith(".part",StringComparison.Ordinal) &&
            Guid.TryParseExact(stage[13..^5],"N",out _);
    }

    private static FileIdentity GrowingIdentity(IReadOnlyDictionary<string,object?> row) =>
        new((string)row["file_volume"]!,(string)row["file_id"]!);

    private void SetGrowingState(string id,string state) =>
        store.Db.Execute("UPDATE plex_growing_exports SET state=? WHERE recording_id=?",state,id);

    private FileStream? OpenGrowing(string path,PlexFolder folder,IReadOnlyDictionary<string,object?> row)
    {
        var id = (string)row["recording_id"]!;
        if (OwnedFileDeletion.ReadDirectory(folder.Root)!=folder.Identity) return null;
        FileStream file;
        try { file = new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.Read); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { SetGrowingState(id,"removed"); return null; }
        try
        {
            if (OwnedFileDeletion.VerifyOpenFile(file,path)==GrowingIdentity(row)) return file;
            SetGrowingState(id,"collision");
        }
        catch { file.Dispose(); throw; }
        file.Dispose();
        return null;
    }

    private void PublishGrowing(PlexFolder folder,IReadOnlyDictionary<string,object?> row,long expectedLength)
    {
        var id = (string)row["recording_id"]!;
        var stage = Path.Combine(folder.Root,(string)row["stage"]!);
        if (OwnedFileDeletion.ReadDirectory(folder.Root)!=folder.Identity) return;
        if (!File.Exists(stage)) { RecoverGrowingRename(folder,row); return; }
        if (OwnedFileDeletion.ReadFile(stage)!=GrowingIdentity(row)) { SetGrowingState(id,"collision"); return; }
        PlexNames.MakeFolders(folder.Root,(string)row["filename"]!);
        store.Db.Transaction(() =>
        {
            if (RecordingContentReview.Held(store,id)) return;
            if (!OwnedFileDeletion.TryPublishOwned(folder.Root,folder.Identity,(string)row["stage"]!,GrowingIdentity(row),expectedLength,(string)row["filename"]!))
            {
                OwnedFileDeletion.Delete(folder.Root,folder.Identity,(string)row["stage"]!,GrowingIdentity(row));
                SetGrowingState(id,"collision");
                return;
            }
            SetGrowingState(id,"live");
        });
    }

    private void RecoverGrowingRename(PlexFolder folder,IReadOnlyDictionary<string,object?> row)
    {
        var id = (string)row["recording_id"]!;
        var path = PlexNames.Full(folder.Root,(string)row["filename"]!);
        try { SetGrowingState(id,OwnedFileDeletion.ReadFile(path)==GrowingIdentity(row)?"live":"collision"); }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { SetGrowingState(id,"removed"); }
    }

    private void Retire(PlexFolder folder,IReadOnlyDictionary<string,object?> row)
    {
        var id = (string)row["recording_id"]!;
        foreach (var key in row["state"] is "staged" ? new[]{"stage","filename"} : new[]{"filename"})
        {
            var name = (string)row[key]!;
            try
            {
                // The staged rename may have happened immediately before a crash.
                if (OwnedFileDeletion.ReadFile(PlexNames.Full(folder.Root,name))==GrowingIdentity(row))
                    OwnedFileDeletion.Delete(folder.Root,folder.Identity,name,GrowingIdentity(row));
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { }
        }
        SetGrowingState(id,"retired");
    }
}
