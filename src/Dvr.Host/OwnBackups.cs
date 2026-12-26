using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dvr.Core;

namespace Dvr.Host;

internal sealed record RestoreRequest(string Name);

// A copy of the settings and the database in a folder the owner chose, made every night, and the way back to one.
// One file per copy: the database, config.json without its tokens, and the saved links, which stay encrypted for this account.
internal static partial class OwnBackups
{
    internal const int Kept = 14, KeptByHand = 3;
    private const string Database = "dvr.sqlite3", Settings = AppSettings.FileName, Marker = "dvr-backup.json", IdentityKey = SecretStore.CatalogIdentityReference + ".dpapi";
    private static readonly SemaphoreSlim one = new(1, 1);

    [GeneratedRegex(@"\Advr-backup-(\d{4}-\d{2}-\d{2})-\d{6}\.zip\z")]
    private static partial Regex OurName();
    [GeneratedRegex(@"\Asecrets/[A-Za-z0-9-]{1,100}\.dpapi\z")]
    private static partial Regex Secret();

    internal static void Initialize(NativeSqlite db)
    {
        db.Execute("CREATE TABLE IF NOT EXISTS own_backups(id INTEGER PRIMARY KEY CHECK(id=1),ok_ms INTEGER,error TEXT,since_ms INTEGER NOT NULL,restored_from TEXT,restored_ms INTEGER)");
        // Set from a restore until the recordings folder has been looked through.
        if (db.Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('own_backups') WHERE name='look_through'") == 0)
            db.Execute("ALTER TABLE own_backups ADD COLUMN look_through INTEGER NOT NULL DEFAULT 0");
    }

    internal static string? Folder(DvrStore store) => AppSettings.Saved(store.StateRoot, "BackupFolder");
    // Where one made with the button goes while no folder is chosen. It guards against a wrong click, not against a dead drive.
    private static string HandFolder(DvrStore store) => Path.Combine(store.StateRoot, "backups", "by-hand");
    private static IEnumerable<string> Folders(DvrStore store) => Folder(store) is { } chosen ? [chosen, HandFolder(store)] : [HandFolder(store)];

    // Which DVR made a copy. Two DVRs may share a folder, and neither may clean up after the other.
    private static string Own(DvrStore store) => SecretHash.Token(Environment.MachineName + "|" + store.StateRoot.ToUpperInvariant())[..16];

    // Null when it went well, or when it is the nightly one and no folder is chosen; otherwise what went wrong. source: a database file that was just checked.
    internal static string? Make(DvrStore store, DateTimeOffset now, string? source = null, string? needed = null, bool byHand = false)
    {
        if ((Folder(store) ?? (byHand ? HandFolder(store) : null)) is not { } folder) return null;
        return Make(store, folder, now, source, needed);
    }

    private static string? Make(DvrStore store, string folder, DateTimeOffset now, string? source, string? needed)
    {
        var ms = now.ToUnixTimeMilliseconds();
        string? error;
        one.Wait();
        try { error = Write(store, folder, now, source, needed); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NativeSqliteException or InvalidDataException) { error = "backup-failed"; }
        finally { one.Release(); }
        store.Db.Execute("""
            INSERT INTO own_backups(id,ok_ms,error,since_ms) VALUES(1,?1,?2,?3)
            ON CONFLICT(id) DO UPDATE SET ok_ms=COALESCE(excluded.ok_ms,ok_ms),error=excluded.error
            """, error is null ? ms : null, error, ms);
        return error;
    }

    private static string? Write(DvrStore store, string folder, DateTimeOffset now, string? source, string? needed)
    {
        // A missing drive must not turn into a new folder somewhere else.
        if (folder == HandFolder(store)) Directory.CreateDirectory(folder);
        else if (!Directory.Exists(folder)) return "backup-folder-missing";
        var scratch = Directory.CreateDirectory(Path.Combine(store.StateRoot, "backups", "own")).FullName;
        var copy = Path.Combine(scratch, "making.sqlite3");
        var at = TimeZoneInfo.ConvertTime(now, HomeTime.Zone);
        string Name() => $"dvr-backup-{at.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.zip";
        while (File.Exists(Path.Combine(folder, Name()))) at = at.AddSeconds(1);
        var name = Name();
        var part = Path.Combine(folder, name + ".part");
        try
        {
            if (source is null)
            {
                NightlyCare.Clear(copy);
                if (Volumes.FreeBytes(scratch) < 2 * new FileInfo(Path.Combine(store.StateRoot, Database)).Length) return "backup-no-room";
                // A connection of its own, so recordings carry on while this one reads.
                using (var own = new NativeSqlite(Path.Combine(store.StateRoot, Database))) own.Execute($"VACUUM INTO '{copy.Replace("'", "''", StringComparison.Ordinal)}'");
                using (var made = new NativeSqlite(copy)) if (!NightlyCare.Sound(made)) return "backup-database-damaged";
                source = copy;
            }
            if (Volumes.FreeBytes(folder) < new FileInfo(source).Length) return "backup-no-room";
            using (var file = new FileStream(part, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var marker = zip.CreateEntry(Marker).Open()) JsonSerializer.Serialize(marker, new { dvr = Own(store), madeMs = now.ToUnixTimeMilliseconds() });
                    zip.CreateEntryFromFile(source, Database, CompressionLevel.Fastest);
                    using (var settings = new StreamWriter(zip.CreateEntry(Settings).Open())) settings.Write(AppSettings.WithoutTokens(store.StateRoot));
                    foreach (var secret in Directory.GetFiles(Path.Combine(store.StateRoot, "secrets"), "*.dpapi"))
                        if (Secret().IsMatch("secrets/" + Path.GetFileName(secret))) zip.CreateEntryFromFile(secret, "secrets/" + Path.GetFileName(secret));
                }
                file.Flush(true);
            }
            // Read back what was written: a copy that can't be opened is worse than none.
            using (var zip = ZipFile.OpenRead(part)) if (zip.GetEntry(Database)?.Length != new FileInfo(source).Length) return "backup-failed";
            File.Move(part, Path.Combine(folder, name));
        }
        finally
        {
            try { NightlyCare.Clear(copy); if (File.Exists(part)) File.Delete(part); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Prune(store, folder, needed);
        return null;
    }

    private sealed record Copy(string Name, string Path, string Day, long MadeMs, long Bytes, bool Mine);

    // Only what a DVR made as a backup. Any other file in the folder is left out of everything.
    private static Copy[] Copies(DvrStore store, string folder)
    {
        if (!Directory.Exists(folder)) return [];
        var own = Own(store); var found = new List<Copy>();
        foreach (var path in Directory.GetFiles(folder, "dvr-backup-*.zip"))
        {
            var name = Path.GetFileName(path);
            if (OurName().Match(name) is not { Success: true } match) continue;
            try
            {
                using var zip = ZipFile.OpenRead(path);
                if (zip.GetEntry(Marker) is not { Length: < 1000 } marker) continue;
                using var text = marker.Open();
                var said = JsonNode.Parse(text);
                found.Add(new(name, path, match.Groups[1].Value, said!["madeMs"]!.GetValue<long>(), new FileInfo(path).Length, said["dvr"]?.GetValue<string>() == own));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        }
        return found.OrderByDescending(x => x.MadeMs).ToArray();
    }

    // The newest of each of the last 14 days there was one. Today's are all kept, so trying a few by hand never costs an older day.
    private static void Prune(DvrStore store, string folder, string? needed)
    {
        var copies = Copies(store, folder).Where(x => x.Mine && x.Name != needed).ToArray();
        var days = copies.GroupBy(x => x.Day).ToArray();
        foreach (var old in folder == HandFolder(store) ? copies.Skip(KeptByHand) : days.Skip(1).SelectMany(day => day.Skip(1)).Concat(days.Skip(Kept).Select(day => day.First())))
            try { File.Delete(old.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static object Report(DvrStore store)
    {
        var folder = Folder(store);
        var row = store.Db.Query("SELECT * FROM own_backups WHERE id=1").SingleOrDefault();
        return new
        {
            folder, folderFound = folder is not null && Directory.Exists(folder), kept = Kept, keptByHand = KeptByHand, lastOkMs = row?["ok_ms"], error = row?["error"], restoredMs = row?["restored_ms"],
            items = Folders(store).SelectMany(x => Copies(store, x)).DistinctBy(x => x.Name).OrderByDescending(x => x.MadeMs).Select(x => new { name = x.Name, madeMs = x.MadeMs, bytes = x.Bytes }).ToArray()
        };
    }

    internal static IEnumerable<HealthWarning> Warnings(DvrStore store, DateTimeOffset now)
    {
        if (Folder(store) is not { } folder || store.Db.Query("SELECT * FROM own_backups WHERE id=1 AND error IS NOT NULL").SingleOrDefault() is not { } row) yield break;
        if (now.ToUnixTimeMilliseconds() - (row["ok_ms"] as long? ?? (long)row["since_ms"]!) > 2 * 86_400_000L)
            yield return new("own-backup-old", false, row["error"] is "backup-no-room" ? "There is too little room for the nightly backup." :
                row["error"] is "backup-folder-missing" ? $"The backup folder can't be found, so nothing is backed up: {folder}" : "The nightly backup keeps failing. Check the backup folder in Settings.");
    }

    private static string Waiting(string state) => Path.Combine(state, "restore");
    private const string Ready = "ready";

    // Checks a copy and lays it out to be put in place at the next start. Nothing that is in use changes yet, except config.json.
    internal static void Prepare(DvrStore store, string name, DateTimeOffset now, Action? stillIdle = null)
    {
        if (Folders(store).SelectMany(x => Copies(store, x)).FirstOrDefault(x => x.Name == name) is not { } copy) throw new FindException(404, "backup-not-found");
        // What is there now is kept as well, so a restore can be undone the same way.
        // On this computer when the backup drive is away: that may be the very reason to go back.
        var folder = Folder(store) is { } chosen && Directory.Exists(chosen) ? chosen : HandFolder(store);
        if (Make(store, folder, now, null, copy.Name) is { } problem) throw new FindException(409, problem);
        one.Wait();
        try
        {
            var waiting = Waiting(store.StateRoot);
            if (Directory.Exists(waiting)) Directory.Delete(waiting, true);
            Directory.CreateDirectory(Path.Combine(waiting, "secrets"));
            using var zip = ZipFile.OpenRead(copy.Path);
            var database = zip.GetEntry(Database) ?? throw new InvalidDataException();
            if (Volumes.FreeBytes(waiting) < database.Length + 256L * 1024 * 1024) throw new FindException(409, "backup-no-room");
            var staged = Path.Combine(waiting, Database);
            database.ExtractToFile(staged);
            foreach (var secret in zip.Entries.Where(x => Secret().IsMatch(x.FullName) && x.Length < 1_000_000)) secret.ExtractToFile(Path.Combine(waiting, "secrets", secret.Name));
            if (File.Exists(Path.Combine(waiting, "secrets", IdentityKey)) && !Readable(store.StateRoot, Path.Combine(waiting, "secrets"))) throw new FindException(409, "backup-other-account");
            using (var db = new NativeSqlite(staged))
            {
                if (!NightlyCare.Sound(db)) throw new InvalidDataException();
                CatalogMigration.CheckCompatibility(db);
                Merge(db, store.StateRoot, copy.Name, now.ToUnixTimeMilliseconds());
            }
            string? settings = null;
            if (zip.GetEntry(Settings) is { Length: < 1_000_000 } entry) { using var text = new StreamReader(entry.Open()); settings = text.ReadToEnd(); }
            stillIdle?.Invoke();
            if (settings is not null) AppSettings.Restore(store.StateRoot, settings);
            File.WriteAllText(Path.Combine(waiting, Ready), copy.Name);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NativeSqliteException or UnauthorizedAccessException or JsonException or InvalidOperationException) { throw new FindException(409, "backup-unreadable"); }
        finally { one.Release(); }
    }

    private static bool Readable(string state, string secrets)
    {
        try
        {
            // A key file, where there is one, stays with the DVR and is never part of a copy.
            foreach (var key in new[] { "secret.key", ".synthetic-test-key" }) if (File.Exists(Path.Combine(state, "secrets", key))) File.Copy(Path.Combine(state, "secrets", key), Path.Combine(secrets, key));
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(new SecretStore(secrets).GetCatalogIdentityKey(false));
            return true;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
        finally { foreach (var key in new[] { "secret.key", ".synthetic-test-key" }) File.Delete(Path.Combine(secrets, key)); }
    }

    // What must not go back in time: the password, who is signed in, keys that were taken back since. And shows that were on
    // after the copy was made are over, not missed, so they aren't all recorded a second time.
    // The same for a nightly copy, when the database itself is damaged. What can still be read from that is taken along.
    internal static bool PrepareNightly(string state, string copy, string name, long now, bool check)
    {
        one.Wait();
        try
        {
            var waiting = Waiting(state);
            if (Directory.Exists(waiting)) Directory.Delete(waiting, true);
            Directory.CreateDirectory(Path.Combine(waiting, "secrets"));
            if (Volumes.FreeBytes(waiting) < new FileInfo(copy).Length + 256L * 1024 * 1024) return false;
            var staged = Path.Combine(waiting, Database);
            File.Copy(copy, staged);
            using (var db = new NativeSqlite(staged))
            {
                if (check && !NightlyCare.Sound(db) || db.Scalar<long>("SELECT COUNT(*) FROM users") < 0) return false;
                CatalogMigration.CheckCompatibility(db);
                try { Merge(db, state, name, now); }
                catch (NativeSqliteException)
                {
                    // Nobody can tell who was signed in or out since the copy, so everyone signs in again.
                    Initialize(db); Redo.Initialize(db);
                    db.Transaction(() => { db.Execute("DELETE FROM sessions"); Restored(db, name, now); });
                    db.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
                }
            }
            File.WriteAllText(Path.Combine(waiting, Ready), name);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
        finally { one.Release(); }
    }

    // What was on between the copy and now is over. It isn't recorded again.
    private static void Restored(NativeSqlite db, string name, long now)
    {
        db.Execute("""
            INSERT OR IGNORE INTO main.redo_bookings(recording_id,at_ms) SELECT r.id,? FROM main.recordings r JOIN main.jobs j ON j.id=r.job_id
            WHERE j.state IN ('scheduled','recording') AND j.end_ms<=?
            """, now, now);
        db.Execute("INSERT INTO main.own_backups(id,since_ms,restored_from,restored_ms,look_through) VALUES(1,?1,?2,?1,1) ON CONFLICT(id) DO UPDATE SET look_through=1,restored_from=excluded.restored_from,restored_ms=excluded.restored_ms,error=NULL", now, name);
    }

    private static void Merge(NativeSqlite db, string state, string name, long now)
    {
        Initialize(db); Redo.Initialize(db);
        db.Execute($"ATTACH DATABASE '{Path.Combine(state, Database).Replace("'", "''", StringComparison.Ordinal)}' AS live");
        db.Transaction(() =>
        {
            db.Execute("""
                UPDATE series_subscriptions SET owner_version=(SELECT l.auth_version FROM live.users l WHERE l.id=owner_id)
                  WHERE owner_id IN (SELECT l.id FROM live.users l) AND owner_version=(SELECT u.auth_version FROM main.users u WHERE u.id=owner_id);
                UPDATE main.users SET username=(SELECT l.username FROM live.users l WHERE l.id=main.users.id),password_hash=(SELECT l.password_hash FROM live.users l WHERE l.id=main.users.id),
                  auth_version=(SELECT l.auth_version FROM live.users l WHERE l.id=main.users.id) WHERE id IN (SELECT l.id FROM live.users l);
                DELETE FROM main.api_credentials WHERE id NOT IN (SELECT l.id FROM live.api_credentials l WHERE l.revoked_ms IS NULL);
                UPDATE main.api_credentials SET actor_auth_version=(SELECT l.actor_auth_version FROM live.api_credentials l WHERE l.id=main.api_credentials.id);
                DELETE FROM main.sessions;
                """);
            var columns = string.Join(',', new[] { "main", "live" }.Select(x => db.Query($"SELECT name FROM pragma_table_info('sessions','{x}')").Select(r => (string)r["name"]!)).Aggregate((a, b) => a.Intersect(b)));
            db.Execute($"INSERT INTO main.sessions({columns}) SELECT {columns} FROM live.sessions WHERE user_id IN (SELECT id FROM main.users)");
            Restored(db, name, now);
        });
        db.Execute("DETACH DATABASE live");
        db.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
    }

    // At the start, once this DVR owns its folder and before the database opens. What was there is set aside, not removed.
    internal static bool Swap(string state)
    {
        var waiting = Waiting(state);
        if (!File.Exists(Path.Combine(waiting, Ready)) || !File.Exists(Path.Combine(waiting, Database))) return false;
        File.Delete(Path.Combine(waiting, Ready));
        var aside = Path.Combine(state, "before-restore");
        if (Directory.Exists(aside)) Directory.Delete(aside, true);
        Directory.CreateDirectory(aside);
        var moved = new List<(string From, string To)>();
        void Move(string from, string to) { File.Move(from, to); moved.Add((from, to)); }
        try
        {
            foreach (var end in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(Path.Combine(state, Database + end))) Move(Path.Combine(state, Database + end), Path.Combine(aside, Database + end));
            Move(Path.Combine(waiting, Database), Path.Combine(state, Database));
            foreach (var secret in Directory.GetFiles(Path.Combine(waiting, "secrets"), "*.dpapi"))
            {
                var place = Path.Combine(state, "secrets", Path.GetFileName(secret));
                // Links saved since then are newer than the copy's. Only the key the database was made with has to be its own.
                if (File.Exists(place) && Path.GetFileName(secret) != IdentityKey) continue;
                if (File.Exists(place)) Move(place, Path.Combine(aside, IdentityKey));
                Directory.CreateDirectory(Path.GetDirectoryName(place)!);
                Move(secret, place);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Back to how it was. The DVR starts with what it had.
            for (var i = moved.Count - 1; i >= 0; i--) File.Move(moved[i].To, moved[i].From);
            return false;
        }
        Directory.Delete(waiting, true);
        return true;
    }

    [GeneratedRegex(@" - ([0-9a-f]{8})( \(Partial\))?\.mkv\z")]
    private static partial Regex FinishedName();

    // Does what follows below once after a restore, as soon as the recordings drive is there. It may be unplugged at that
    // moment, so whatever records or puts recordings together asks this first.
    private static readonly object looking = new();
    internal static void LookThrough(DvrStore store)
    {
        if (!store.LookThrough) return;
        lock (looking)
        {
            if (!store.LookThrough || !DriveThere(store)) return;
            FindFinished(store);
            // Gone halfway: everything is looked at again next time.
            if (!DriveThere(store)) return;
            store.Db.Execute("UPDATE own_backups SET look_through=0 WHERE id=1");
            store.LookThrough = false;
        }
    }

    // An empty folder under the same name, on another drive, isn't it.
    private static bool DriveThere(DvrStore store)
    {
        try
        {
            if (!Directory.Exists(store.MediaRoot)) return false;
            var known = store.Db.Query("SELECT root_volume,root_file_id FROM settings WHERE id=1").Single();
            if (known["root_volume"] is not string volume || known["root_file_id"] is not string file) return true;
            var found = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            return found.Volume == volume && found.FileId == file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException and not NativeSqliteException or System.ComponentModel.Win32Exception) { return false; }
    }

    // After a restore. The database is from before some recordings were finished, but their files are there: a file
    // only gets its name, with the recording's own number in it, once it has been checked. Without this they would be made
    // a second time and get in each other's way.
    private static void FindFinished(DvrStore store)
    {
        var folder = Path.Combine(store.MediaRoot, "Other");
        var files = (Directory.Exists(folder) ? Directory.GetFiles(folder, "*.mkv") : []).Select(path => (Path: path, Name: FinishedName().Match(Path.GetFileName(path)))).Where(x => x.Name.Success)
            .GroupBy(x => x.Name.Groups[1].Value).ToDictionary(g => g.Key, g => g.OrderBy(x => x.Name.Groups[2].Success).First());
        var open = store.Db.Query("""
            SELECT r.id,r.job_id,j.start_ms FROM recordings r JOIN jobs j ON j.id=r.job_id
            WHERE r.published_path IS NULL AND r.deletion_state='none' AND j.state<>'cancelled' AND length(r.id)=32
              AND (SELECT COUNT(*) FROM recordings o WHERE substr(o.id,1,8)=substr(r.id,1,8))=1
            """);
        foreach (var row in open)
        {
            var id = (string)row["id"]!;
            try
            {
                if (files.TryGetValue(id[..8], out var file) && new FileInfo(file.Path) is { Length: > 0 } info)
                {
                    var identity = OwnedFileDeletion.ReadFile(file.Path);
                    var relative = "Other/" + info.Name; var state = file.Name.Groups[2].Success ? "partial" : "complete";
                    var made = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    store.Db.Transaction(() =>
                    {
                        store.Db.Execute("""
                            INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,?,?,'published',?,?,?,?,?)
                            ON CONFLICT(recording_id) DO UPDATE SET final_relative_path=excluded.final_relative_path,state='published',file_volume=excluded.file_volume,
                              file_id=excluded.file_id,byte_length=excluded.byte_length,updated_ms=excluded.updated_ms
                            """, id, $".working/{id}/finalization/output.mkv", relative, identity.Volume, identity.FileId, info.Length, made, made);
                        store.Db.Execute("""
                            UPDATE recordings SET status=?,started_ms=COALESCE(started_ms,?),finished_ms=COALESCE(finished_ms,?),has_media=1,
                              published_path=?,published_volume=?,published_file_id=?,version=version+1 WHERE id=?
                            """, state, row["start_ms"], made, relative, identity.Volume, identity.FileId, id);
                        store.Db.Execute("UPDATE jobs SET state=?,reason=NULL,version=version+1 WHERE id=?", state, row["job_id"]);
                    });
                    continue;
                }
                // Half-made files the database doesn't know would keep the real one from being made. They are only renamed; the Recordings page lists them.
                var known = store.Db.Scalar<string>("SELECT file_id FROM finalization_outputs WHERE recording_id=?", id);
                foreach (var name in new[] { "output.mkv", "joined.mkv" })
                {
                    var half = Path.Combine(store.MediaRoot, ".working", id, "finalization", name);
                    // Anything written since this DVR started is being made right now.
                    if (File.Exists(half) && File.GetLastWriteTimeUtc(half) < store.Opened && OwnedFileDeletion.ReadFile(half).FileId != known) File.Move(half, $"{half}.{Guid.NewGuid():N}{RestoreLeftovers.Ending}");
                }
            }
            // The recording stays as the database has it.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        }
    }

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/own-backups", (DvrStore store) => ChannelToolsEndpoints.Reply(() => Report(store)));
        api.MapPost("/own-backups", (DvrStore store) => ChannelToolsEndpoints.ReplyAsync(() => Task.Run(() =>
            Make(store, DateTimeOffset.UtcNow, byHand: true) is { } problem ? throw new FindException(409, problem) : Report(store))));
        api.MapPost("/own-backups/restore", (RestoreRequest body, DvrStore store, IHostApplicationLifetime app) => ChannelToolsEndpoints.ReplyAsync(() => Task.Run(() =>
        {
            void Idle() { if (store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IN ('active','draining')") > 0) throw new FindException(409, "restart-recording-now"); }
            Idle();
            Prepare(store, body.Name, DateTimeOffset.UtcNow, Idle);
            SelfRepair.RestartSoon(store.StateRoot, app);
            return new { restarting = true };
        })));
    }
}
