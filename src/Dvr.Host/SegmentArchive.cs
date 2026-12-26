using System.Security.Cryptography;

namespace Dvr.Host;

internal sealed class SegmentArchive(DvrStore store, StorageGate storage, IConfiguration config, ILogger<SegmentArchive> logger)
    : BackgroundService
{
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS segment_archive_root(id INTEGER PRIMARY KEY CHECK(id=1),path TEXT NOT NULL,volume TEXT NOT NULL,file_id TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS segment_archives(segment_id TEXT PRIMARY KEY,recording_id TEXT NOT NULL,
            state TEXT NOT NULL,stage TEXT NOT NULL,volume TEXT NOT NULL,file_id TEXT NOT NULL,bytes INTEGER NOT NULL,sha256 TEXT);
        CREATE INDEX IF NOT EXISTS segment_archive_by_recording ON segment_archives(recording_id,state);
        """);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (store.NewCaptureSpool == null && string.IsNullOrWhiteSpace(config["Dvr:SegmentArchiveRoot"]) &&
            store.Db.Scalar<long>("SELECT COUNT(*) FROM capture_spools")==0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        do
        {
            using var work = store.Activity.TryEnter(out _);
            if (work is null) continue;
            try { await SweepAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Recording archive is unavailable ({Code}).", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        if (storage.ConfigurationIssue() != null) return;
        var spoolMode = store.NewCaptureSpool != null || store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM capture_spools)") == 1;
        var target = config["Dvr:SegmentArchiveRoot"];
        if (string.IsNullOrWhiteSpace(target))
        {
            if (!spoolMode) return;
            target = Path.Combine(store.MediaRoot,"Segments");
            if (store.Db.Scalar<long>("SELECT COUNT(*) FROM segment_archive_root") == 0) Directory.CreateDirectory(target);
        }
        if (!Path.IsPathFullyQualified(target)) throw new InvalidDataException("archive-root-not-absolute");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var archiveInsideLibrary = root.Equals(Path.Combine(store.MediaRoot,"Segments"),StringComparison.OrdinalIgnoreCase) ||
            root.Equals(Path.Combine(store.MediaRoot,"Archive"),StringComparison.OrdinalIgnoreCase);
        var sameDrive = Volumes.Same(store.MediaRoot, root);
        if (!Volumes.Fixed(root) || (spoolMode ? !sameDrive || Overlap(root,store.MediaRoot) && !archiveInsideLibrary : sameDrive) ||
            Volumes.IsRoot(root) || Overlap(store.StateRoot, root))
            throw new InvalidDataException("archive-requires-dedicated-folder-on-another-volume");
        if (config["Dvr:PlexExportRoot"] is {Length: > 0} plex && Path.IsPathFullyQualified(plex) && Overlap(root,Path.GetFullPath(plex)))
            throw new InvalidDataException("archive-and-plex-require-separate-folders");
        var rootId = OwnedFileDeletion.ReadDirectory(root);
        store.Db.Execute("INSERT OR IGNORE INTO segment_archive_root VALUES(1,?,?,?)", root, rootId.Volume, rootId.FileId);
        if (!string.Equals(PinnedRoot(store), root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("archive-root-changed");
        var quota = config.GetValue<long?>("Dvr:SegmentArchiveQuotaBytes") ?? 512L * 1024 * 1024 * 1024;
        var reserve = store.Db.Scalar<long>("SELECT reserve_bytes FROM settings WHERE id=1");
        var budget = Math.Max(0, quota) - StorageGate.MeasureUsed(root);
        if (spoolMode) budget = Math.Min(budget,storage.Check().AdditionalCapacityBytes);

        foreach (var row in store.Db.Query("""
            SELECT s.id,s.recording_id,s.relative_path,s.file_volume,s.file_id AS source_id,s.byte_length,a.state,
                a.stage,a.volume,a.file_id,a.sha256 FROM recording_segments s
            JOIN recordings r ON r.id=s.recording_id JOIN jobs j ON j.id=r.job_id LEFT JOIN finalization_outputs f ON f.recording_id=r.id
            LEFT JOIN segment_archives a ON a.segment_id=s.id
            WHERE r.status IN ('partial','complete') AND r.deletion_state='none' AND r.has_media=1
                AND ((f.state='published' AND r.published_path=f.final_relative_path AND r.published_volume=f.file_volume AND r.published_file_id=f.file_id)
                  OR (j.reason='feed-fallback-segment-playback' AND r.published_path IS NULL))
                AND (?=0 OR EXISTS(SELECT 1 FROM capture_spools p WHERE p.recording_id=r.id))
                AND (a.state IS NULL OR a.state IN ('copying','staged'))
            ORDER BY r.finished_ms,s.epoch,s.ordinal
            """,spoolMode ? 1 : 0))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var id = (string)row["id"]!;
                if (!Guid.TryParseExact(id, "N", out _) || row["file_volume"] is not string volume || row["source_id"] is not string fileId) continue;
                var bytes = (long)row["byte_length"]!;
                var published = Path.Combine(root, id + ".ts");
                if (row["state"] is string state)
                {
                    await RecoverAsync(root, rootId, row, state, ct);
                    continue;
                }
                if (bytes <= 0 || bytes > budget || bytes > Volumes.FreeBytes(root) - reserve || File.Exists(published)) continue;
                var source = SourcePath(store, row);
                using var input = OwnedFileDeletion.OpenVerifiedRead(source, new(volume, fileId), bytes);
                var stageName = id + "." + Guid.NewGuid().ToString("N") + ".part";
                var stage = Path.Combine(root, stageName);
                if (OwnedFileDeletion.ReadDirectory(root) != rootId) return;
                using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
                {
                    var stagedId = OwnedFileDeletion.ReadFile(stage);
                    if (store.Db.Execute("""
                        INSERT INTO segment_archives(segment_id,recording_id,state,stage,volume,file_id,bytes)
                        SELECT ?,?,'copying',?,?,?,? WHERE EXISTS(SELECT 1 FROM recordings WHERE id=? AND deletion_state='none')
                        """, id, row["recording_id"], stageName, stagedId.Volume, stagedId.FileId, bytes, row["recording_id"]) == 0)
                    {
                        output.Dispose();
                        OwnedFileDeletion.Delete(root, rootId, stageName, stagedId);
                        continue;
                    }
                    budget -= bytes;
                    await input.CopyToAsync(output, ct);
                    output.Flush(true);
                    input.Position = output.Position = 0;
                    var digest = await SHA256.HashDataAsync(input, ct);
                    var copied = await SHA256.HashDataAsync(output, ct);
                    if (output.Length != bytes || !digest.SequenceEqual(copied))
                        throw new IOException("archive-copy-verification-failed");
                    store.Db.Execute("UPDATE segment_archives SET state='staged',sha256=? WHERE segment_id=?", Convert.ToHexString(digest), id);
                }
                File.Move(stage, published);
                store.Db.Execute("UPDATE segment_archives SET state='durable' WHERE segment_id=?", id);
            }
            catch (Exception ex) when (FileFailure(ex)) { logger.LogWarning("A recording segment is awaiting archive ({Code}).", ex.GetType().Name); }
        }
        foreach (var row in store.Db.Query($"""
            SELECT a.segment_id AS id,a.recording_id,a.volume,a.file_id,a.bytes,a.sha256,s.relative_path,s.file_volume,s.file_id AS source_id
            FROM segment_archives a JOIN recording_segments s ON s.id=a.segment_id JOIN recordings r ON r.id=a.recording_id
            WHERE a.state='durable' AND r.deletion_state='none' AND {PlaybackLeaseService.RetentionGuard("r.id")}
            AND NOT EXISTS(SELECT 1 FROM recording_segments q LEFT JOIN segment_archives t ON t.segment_id=q.id
                WHERE q.recording_id=r.id AND (t.state IS NULL OR t.state NOT IN ('durable','released')))
            """, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var id = (string)row["id"]!;
                var archive = Path.Combine(root, id + ".ts");
                using var pinned = OwnedFileDeletion.OpenVerifiedRead(archive, new((string)row["volume"]!, (string)row["file_id"]!), (long)row["bytes"]!);
                if (Convert.ToHexString(await SHA256.HashDataAsync(pinned, ct)) != row["sha256"] as string) continue;
                var source = SourcePath(store, row);
                var expected = new FileIdentity((string)row["file_volume"]!, (string)row["source_id"]!);
                store.Db.Transaction(() =>
                {
                    if (store.Db.Scalar<long>($"""
                        SELECT COUNT(*) FROM recordings r WHERE r.id=? AND r.deletion_state='none'
                          AND {PlaybackLeaseService.RetentionGuard("r.id")}
                        """, row["recording_id"], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) != 1) return;
                    var approved = store.Db.Query("SELECT root_volume,root_file_id FROM settings WHERE id=1").Single();
                    var spool = CaptureSpool.Find(store,(string)row["recording_id"]!);
                    var sourceRoot = spool == null ? new FileIdentity((string)approved["root_volume"]!, (string)approved["root_file_id"]!) :
                        new FileIdentity((string)spool["volume"]!,(string)spool["file_id"]!);
                    var sourceDirectory = spool == null ? store.MediaRoot : (string)spool["path"]!;
                    if (OwnedFileDeletion.ReadDirectory(sourceDirectory) != sourceRoot) return;
                    try
                    {
                        _ = File.GetAttributes(source);
                        OwnedFileDeletion.Delete(sourceDirectory, sourceRoot, (string)row["relative_path"]!, expected);
                    }
                    catch (FileNotFoundException) { } // Crash after deleting the registered source.
                    store.Db.Execute("UPDATE segment_archives SET state='released' WHERE segment_id=?", id);
                });
            }
            catch (Exception ex) when (FileFailure(ex)) { logger.LogWarning("A temporary segment was retained ({Code}).", ex.GetType().Name); }
        }
    }

    private async Task RecoverAsync(string root, FileIdentity rootId, IReadOnlyDictionary<string, object?> row, string state, CancellationToken ct)
    {
        var id = (string)row["id"]!;
        var name = (string)row["stage"]!;
        if (!name.StartsWith(id + ".", StringComparison.Ordinal) || !name.EndsWith(".part", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[(id.Length + 1)..^5], "N", out _)) throw new InvalidDataException("invalid-archive-stage");
        var staged = Path.Combine(root, name);
        var published = Path.Combine(root, id + ".ts");
        var identity = new FileIdentity((string)row["volume"]!, (string)row["file_id"]!);
        if (state == "copying")
        {
            try { _ = File.GetAttributes(staged); OwnedFileDeletion.Delete(root, rootId, name, identity); }
            catch (FileNotFoundException) { }
            store.Db.Execute("DELETE FROM segment_archives WHERE segment_id=? AND state='copying'", id);
            return;
        }
        var moved = File.Exists(published);
        if (!moved)
        {
            try { _ = File.GetAttributes(staged); }
            catch (FileNotFoundException)
            {
                // The archive volume lost this incomplete publication. The original is still authoritative.
                store.Db.Execute("DELETE FROM segment_archives WHERE segment_id=? AND state='staged'", id);
                return;
            }
        }
        using (var check = OwnedFileDeletion.OpenVerifiedRead(moved ? published : staged, identity, (long)row["byte_length"]!))
            if (Convert.ToHexString(await SHA256.HashDataAsync(check, ct)) != row["sha256"] as string) return;
        if (!moved) File.Move(staged, published);
        store.Db.Execute("UPDATE segment_archives SET state='durable' WHERE segment_id=?", id);
    }

    internal static FileStream? TryOpen(DvrStore store, string id, out bool archivedOnly)
    {
        archivedOnly = false;
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        var row = store.Db.Query("SELECT state,volume,file_id,bytes FROM segment_archives WHERE segment_id=? AND state IN ('durable','released')", id).SingleOrDefault();
        if (row is null) return null;
        archivedOnly = row["state"] is "released";
        try { return OwnedFileDeletion.OpenVerifiedRead(Path.Combine(PinnedRoot(store), id + ".ts"), new((string)row["volume"]!, (string)row["file_id"]!), (long)row["bytes"]!); }
        catch (Exception ex) when (FileFailure(ex)) { return null; }
    }

    internal static void DeleteRetained(DvrStore store, string recording)
    {
        foreach (var row in store.Db.Query("SELECT * FROM segment_archives WHERE recording_id=? AND state IN ('durable','released')", recording))
        {
            var id = (string)row["segment_id"]!;
            if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("invalid-archive-segment");
            var root = PinnedRoot(store);
            try
            {
                _ = File.GetAttributes(Path.Combine(root, id + ".ts"));
                OwnedFileDeletion.Delete(root, OwnedFileDeletion.ReadDirectory(root), id + ".ts", new((string)row["volume"]!, (string)row["file_id"]!));
            }
            catch (FileNotFoundException) { }
            store.Db.Execute("UPDATE segment_archives SET state='deleted' WHERE segment_id=?", id);
        }
    }

    private static string PinnedRoot(DvrStore store)
    {
        var row = store.Db.Query("SELECT * FROM segment_archive_root WHERE id=1").Single();
        var root = (string)row["path"]!;
        if (OwnedFileDeletion.ReadDirectory(root) != new FileIdentity((string)row["volume"]!, (string)row["file_id"]!))
            throw new InvalidOperationException("archive-root-replaced");
        return root;
    }

    private static string SourcePath(DvrStore store, IReadOnlyDictionary<string, object?> row)
    {
        var relative = (string)row["relative_path"]!;
        var parts = relative.Split('/');
        if (parts.Length != 4 || parts[0] != ".working" || parts[1] != (string)row["recording_id"]! ||
            !parts[2].StartsWith("epoch-", StringComparison.Ordinal) || !parts[3].EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
            parts.Any(p => p.Length == 0 || p.Contains("..", StringComparison.Ordinal) || p.IndexOfAny(FileNames.Forbidden) >= 0))
            throw new InvalidDataException("invalid-segment-path");
        return Path.Combine(CaptureSpool.Root(store,(string)row["recording_id"]!), relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private static bool Overlap(string left, string right)
    {
        var a = Path.TrimEndingDirectorySeparator(left) + Path.DirectorySeparatorChar;
        var b = Path.TrimEndingDirectorySeparator(right) + Path.DirectorySeparatorChar;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }
    private static bool FileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception;
}
