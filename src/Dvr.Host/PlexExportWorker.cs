using System.Security.Cryptography;

namespace Dvr.Host;

internal sealed partial class PlexExportWorker(DvrStore store, StorageGate storage, IConfiguration config,
    ILogger<PlexExportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config["Dvr:PlexExportRoot"])) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        long nextFinal = 0;
        do
        {
            using var activity = store.Activity.TryEnter(out _);
            if (activity is null) continue;
            try
            {
                if (Environment.TickCount64 >= nextFinal)
                {
                    await ExportAsync(ct);
                    nextFinal = Environment.TickCount64 + 20_000;
                }
                await UpdateGrowingFilesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Plex export is waiting ({Reason}).", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private sealed record PlexFolder(string Root, FileIdentity Identity, long Quota, long Reserve);

    private PlexFolder? Destination()
    {
        if (storage.ConfigurationIssue() is not null || config["Dvr:PlexExportRoot"] is not { Length: > 0 } configured) return null;
        if (!Path.IsPathFullyQualified(configured)) throw new InvalidDataException("plex-folder-not-absolute");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
        if (!Volumes.Fixed(root) || Volumes.IsRoot(root) ||
            Overlaps(root, store.StateRoot) || Overlaps(root, store.MediaRoot) &&
            !root.Equals(Path.Combine(store.MediaRoot, "Plex"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("plex-folder-not-dedicated");
        var rootIdentity = OwnedFileDeletion.ReadDirectory(root);
        var quota = config.GetValue<long?>("Dvr:PlexExportQuotaBytes") ?? 512L * 1024 * 1024 * 1024;
        var reserve = store.Db.Scalar<long>("SELECT reserve_bytes FROM settings WHERE id=1");
        return new(root,rootIdentity,quota,reserve);
    }

    private bool exportTableReady;

    internal void EnsureExportReceipts()
    {
        if (exportTableReady) return;
        store.Db.Execute("""
            CREATE TABLE IF NOT EXISTS plex_exports(recording_id TEXT PRIMARY KEY,state TEXT NOT NULL,
                root_volume TEXT NOT NULL,root_id TEXT NOT NULL,filename TEXT NOT NULL,stage TEXT NOT NULL,
                file_volume TEXT NOT NULL,file_id TEXT NOT NULL,bytes INTEGER NOT NULL,sha256 TEXT,
                commercial_free INTEGER NOT NULL,delivered_ms INTEGER)
            """);
        exportTableReady = true;
    }

    internal async Task ExportAsync(CancellationToken ct)
    {
        if (Destination() is not { } destination) return;
        var (root,rootIdentity,quota,_) = destination;
        EnsureExportReceipts();
        if (quota <= 0) return;
        // A staged row survives death between publishing the file and committing the receipt.
        foreach (var entry in store.Db.Query("SELECT * FROM plex_exports WHERE state IN ('copying','staged')"))
        {
            ct.ThrowIfCancellationRequested();
            if (entry["root_volume"] as string != rootIdentity.Volume || entry["root_id"] as string != rootIdentity.FileId) continue;
            try { await RecoverAsync(destination, entry, ct); }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                logger.LogWarning("A staged Plex export is waiting ({Reason}).", ex.GetType().Name);
            }
        }
        // The full recording goes in straight away. If an ad-free copy follows, it takes over the same file name.
        var candidates = store.Db.Query("""
            SELECT r.id,r.job_id,r.published_path,r.published_volume,r.published_file_id,f.byte_length,
                CASE WHEN e.play_tested=1 THEN e.state END AS cut_state,e.relative_path,e.file_volume,e.file_id,e.byte_length AS cut_length
            FROM recordings r JOIN finalization_outputs f ON f.recording_id=r.id AND f.state='published'
                AND f.final_relative_path=r.published_path AND f.file_volume=r.published_volume AND f.file_id=r.published_file_id
            LEFT JOIN commercial_exports e ON e.recording_id=r.id
            WHERE r.status IN ('complete','partial') AND r.has_media=1 AND r.deletion_state='none' AND f.byte_length>0
                AND NOT EXISTS(SELECT 1 FROM plex_exports p WHERE p.recording_id=r.id)
            ORDER BY r.finished_ms,r.id
            """);
        foreach (var row in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (RecordingContentReview.HoldExport(store, (string)row["id"]!, ct)) continue;
                var cut = row["cut_state"] is "published";
                if (row[cut ? "cut_length" : "byte_length"] is not long length || length <= 0) continue;
                if (row[cut ? "relative_path" : "published_path"] is not string relative ||
                    row[cut ? "file_volume" : "published_volume"] is not string volume ||
                    row[cut ? "file_id" : "published_file_id"] is not string fileId) continue;
                var original = MediaName((string)row["published_path"]!);
                var name = MediaName(relative);
                if (cut && !CommercialRemovalWorker.IsCopy(name)) continue;
                var expected = new FileIdentity(volume, fileId);
                var path = Path.Combine(store.MediaRoot, "Other", name);
                using var source = OwnedFileDeletion.OpenVerifiedRead(path, expected, length);
                if (OwnedFileDeletion.ReadDirectory(root) != rootIdentity) return;
                if (File.Exists(Path.Combine(root, original))) continue; // An existing Plex file has its own owner.
                var id = (string)row["id"]!;
                var filename = ExportName(original, id, (string)row["job_id"]!);
                if (filename != original && File.Exists(PlexNames.Full(root, filename))) continue;
                var capacity = ExportHeadroom(destination);
                if (capacity < length && !ReleaseRoomForFinal(destination,id,length,capacity)) continue;
                var stageName = ".dvr-" + Guid.NewGuid().ToString("N") + ".part";
                var stage = Path.Combine(root, stageName);
                using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
                {
                    var identity = OwnedFileDeletion.ReadFile(stage);
                    store.Db.Execute("""
                        INSERT INTO plex_exports(recording_id,state,root_volume,root_id,filename,stage,file_volume,file_id,bytes,commercial_free)
                        VALUES(?,'copying',?,?,?,?,?,?,?,?)
                        """, id, rootIdentity.Volume, rootIdentity.FileId, filename, stageName, identity.Volume, identity.FileId, length, cut ? 1 : 0);
                    var copied = await HashFinalAsync(source, output, destination, ct);
                    output.Flush(true);
                    output.Position = 0;
                    var digest = await HashFinalAsync(output, null, destination, ct);
                    if (output.Length != length || !digest.SequenceEqual(copied))
                        throw new IOException("plex-copy-verification-failed");
                    store.Db.Execute("UPDATE plex_exports SET state='staged',sha256=? WHERE recording_id=?",
                        Convert.ToHexString(digest), id);
                }
                if (OwnedFileDeletion.ReadDirectory(root) != rootIdentity) return;
                PlexNames.MakeFolders(root, filename);
                PublishIfAllowed(id,stage,PlexNames.Full(root, filename));
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                logger.LogWarning("Plex export will revisit a finalized recording ({Reason}).", ex.GetType().Name);
            }
        }
        await SwapAsync(destination, ct);
    }

    private long nextGrowingCheck;

    // Read the staged file back independently before publishing. The same bounded loop
    // keeps live previews moving during both the copy and its verification on slow disks.
    private async Task<byte[]> HashFinalAsync(FileStream input, FileStream? copyTo, PlexFolder folder, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            // The growing writer may spend only the headroom left after the final copy.
            var remaining = copyTo is null ? 0 : input.Length - copyTo.Position;
            if (copyTo is not null && copyTo.Position % (16 * 1024 * 1024) == 0 &&
                Volumes.FreeBytes(folder.Root) - folder.Reserve < remaining)
                throw new IOException("plex-reserve-reached");
            if (Environment.TickCount64 >= nextGrowingCheck)
            {
                try { await GrowAsync(folder, ct, remaining); }
                catch (Exception ex) when (IsFileFailure(ex))
                {
                    logger.LogWarning("Plex preview is waiting during final export ({Reason}).", ex.GetType().Name);
                }
                nextGrowingCheck = Environment.TickCount64 + 2_000;
            }
            hash.AppendData(buffer, 0, read);
            if (copyTo is not null) await copyTo.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return hash.GetHashAndReset();
    }

    private async Task RecoverAsync(PlexFolder folder, IReadOnlyDictionary<string, object?> row, CancellationToken ct)
    {
        var root = folder.Root;
        var rootId = folder.Identity;
        var id = (string)row["recording_id"]!;
        var stageName = (string)row["stage"]!;
        var filename = (string)row["filename"]!;
        if (stageName.Length != 42 || !stageName.StartsWith(".dvr-", StringComparison.Ordinal) ||
            !stageName.EndsWith(".part", StringComparison.Ordinal) || !Guid.TryParseExact(stageName[5..^5], "N", out _) ||
            !PlexNames.Valid(filename, ".mkv") || OwnedFileDeletion.ReadDirectory(root) != rootId) return;
        var stage = Path.Combine(root, stageName);
        var identity = new FileIdentity((string)row["file_volume"]!, (string)row["file_id"]!);
        try { _ = File.GetAttributes(stage); }
        catch (FileNotFoundException)
        {
            if (row["state"] is "staged") MarkDelivered(id); // Moved, then possibly removed by Plex.
            else store.Db.Execute("DELETE FROM plex_exports WHERE recording_id=? AND state='copying'", id);
            return;
        }
        if (OwnedFileDeletion.ReadFile(stage) != identity) return;
        if (row["state"] is "copying")
        {
            OwnedFileDeletion.Delete(root, rootId, stageName, identity);
            store.Db.Execute("DELETE FROM plex_exports WHERE recording_id=? AND state='copying'", id);
            return;
        }
        var destination = PlexNames.Full(root, filename);
        if (File.Exists(destination))
        {
            // A foreign file won the destination during staging. Preserve it and retire our own scratch.
            OwnedFileDeletion.Delete(root, rootId, stageName, identity);
            store.Db.Execute("UPDATE plex_exports SET state='collision' WHERE recording_id=? AND state='staged'", id);
            return;
        }
        if (RecordingContentReview.Held(store,id)) return;
        using (var stream = OwnedFileDeletion.OpenVerifiedRead(stage, identity, (long)row["bytes"]!))
            if (Convert.ToHexString(await HashFinalAsync(stream, null, folder, ct)) != (string)row["sha256"]!) return;
        PlexNames.MakeFolders(root, filename);
        PublishIfAllowed(id,stage,destination);
    }

    private void PublishIfAllowed(string id,string stage,string destination) => store.Db.Transaction(() =>
    {
        if (RecordingContentReview.Held(store,id)) return;
        File.Move(stage,destination);
        MarkDelivered(id);
    });

    private void MarkDelivered(string id) => store.Db.Execute(
        "UPDATE plex_exports SET state='delivered',delivered_ms=? WHERE recording_id=? AND state='staged'",
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id);

    private static bool IsFileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException
        or InvalidOperationException or System.ComponentModel.Win32Exception;

    private string ExportName(string original, string recordingId, string jobId)
    {
        if (!Guid.TryParseExact(recordingId, "N", out _)) return original;
        var suffix = " - " + recordingId[..8];
        var stem = Path.GetFileNameWithoutExtension(original);
        var position = stem.LastIndexOf(suffix, StringComparison.Ordinal);
        if (position <= 0 || stem[(position + suffix.Length)..] is not ("" or " (Partial)")) return original;
        return PlexPath(recordingId, jobId, stem[(position + suffix.Length)..] + ".mkv") ?? original;
    }

    private string? PlexPath(string recordingId, string jobId, string ending)
    {
        var row = store.Db.Query($"""
            SELECT g.title,g.category,g.start_ms,g.export_number,a.original_air_date FROM ({PlexProgrammeGuide.Jobs}) g
            JOIN jobs j ON j.id=g.job_id LEFT JOIN programmes p ON p.id=j.programme_id LEFT JOIN guide_airings a ON a.id=p.airing_id
            WHERE g.job_id=?
            """, jobId).SingleOrDefault();
        return row is null ? null : PlexNames.Path((string)row["title"]!, recordingId, row["category"] as string, row["export_number"] as long?,
            row["original_air_date"] as string, TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds((long)row["start_ms"]!), zone), ending);
    }

    private readonly TimeZoneInfo zone = HomeTime.Zone;

    private static bool Overlaps(string left, string right)
    {
        var a = Path.TrimEndingDirectorySeparator(left) + Path.DirectorySeparatorChar;
        var b = Path.TrimEndingDirectorySeparator(right) + Path.DirectorySeparatorChar;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    private static string MediaName(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length != 2 || parts[0] != "Other" || parts[1].IndexOfAny(FileNames.Forbidden) >= 0 ||
            !parts[1].EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("plex-media-path-invalid");
        return parts[1];
    }
}
