using System.IO.Compression;
using System.Text.Json;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class OwnBackupsTests
{
    private static Dictionary<string, JsonElement> Changes(object values) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(values))!;
    private static string Refused(Action action) { try { action(); return ""; } catch (FindException ex) { return ex.Code; } }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("own-backups-keep-fourteen-days-and-nothing-else-is-touched", () => WithStore((store, _) =>
        {
            var folder = Path.Combine(Path.GetDirectoryName(store.StateRoot)!, "copies");
            Require(OwnBackups.Make(store, DateTimeOffset.UtcNow) is null && OwnBackups.Folder(store) is null, "backed up without a folder");
            Require(Refused(() => AppSettings.Save(store.StateRoot, store.MediaRoot, Changes(new { BackupFolder = Path.Combine(store.MediaRoot, "copies") }))) == "backup-folder-in-recordings", "accepted a folder between the recordings");
            AppSettings.Save(store.StateRoot, store.MediaRoot, Changes(new { BackupFolder = folder, PlexToken = "plex-token-value", TimeZone = "America/Toronto" }));
            var first = new DateTimeOffset(2026, 3, 1, 4, 0, 0, TimeSpan.FromHours(-5));
            File.WriteAllText(Path.Combine(folder, "holiday.zip"), "mine");
            File.WriteAllText(Path.Combine(folder, "dvr-backup-2020-01-01-040000.zip"), "not a backup");
            for (var day = 0; day < 17; day++) Require(OwnBackups.Make(store, first.AddDays(day)) is null, "no backup on day " + day);
            Require(OwnBackups.Make(store, first.AddDays(16).AddHours(5)) is null, "no backup by hand");
            var names = Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
            Require(names.Length == 17 && names.Contains("holiday.zip") && names.Contains("dvr-backup-2020-01-01-040000.zip"), "wrong files: " + string.Join(",", names));
            Require(names.Count(x => x!.StartsWith("dvr-backup-2026-03-17")) == 2 && names.Contains("dvr-backup-2026-03-04-040000.zip") && !names.Contains("dvr-backup-2026-03-03-040000.zip"), "wrong days: " + string.Join(",", names));
            using (var zip = ZipFile.OpenRead(Path.Combine(folder, "dvr-backup-2026-03-04-040000.zip")))
            {
                using var settings = new StreamReader(zip.GetEntry("config.json")!.Open()); var text = settings.ReadToEnd();
                Require(text.Contains("America/Toronto") && !text.Contains("plex-token-value"), "settings are missing or carry a token");
                Require(zip.Entries.All(e => e.FullName is "dvr.sqlite3" or "config.json" or "dvr-backup.json" || e.FullName.EndsWith(".dpapi")), "something else is in there");
            }
            // The drive is gone: no folder is made in its place, and it's said when it lasts.
            Directory.Move(folder, folder + "-away");
            Require(OwnBackups.Make(store, first.AddDays(17)) == "backup-folder-missing" && !Directory.Exists(folder), "a missing drive wasn't noticed");
            Require(!OwnBackups.Warnings(store, first.AddDays(17)).Any() && OwnBackups.Warnings(store, first.AddDays(20)).Single().Text.Contains("can't be found"), "wrong warning");
        }));
        yield return ("backup-by-hand-works-without-choosing-a-folder", () => WithStore((store, now) =>
        {
            var state = store.StateRoot; var media = store.MediaRoot; var at = DateTimeOffset.UtcNow.AddDays(-9);
            string[] Names(DvrStore from) => JsonSerializer.SerializeToElement(OwnBackups.Report(from)).GetProperty("items").EnumerateArray().Select(x => x.GetProperty("name").GetString()!).ToArray();
            Job(store, "soon", "c", now + 7_200_000, now + 9_000_000);
            for (var day = 0; day < 5; day++) Require(OwnBackups.Make(store, at.AddDays(day), byHand: true) is null, "no backup by hand");
            Require(Names(store) is { Length: OwnBackups.KeptByHand } kept && Directory.GetFiles(state, "dvr-backup-*.zip", SearchOption.AllDirectories).Length == OwnBackups.KeptByHand, "they pile up");
            Require(OwnBackups.Make(store, at.AddDays(6)) is null && Names(store).Length == OwnBackups.KeptByHand, "the nightly one ran without a folder");
            store.Db.Execute("DELETE FROM jobs");
            // The oldest: the copy made just before a restore must not push it out.
            OwnBackups.Prepare(store, Names(store)[^1], DateTimeOffset.UtcNow);
            store.Dispose();
            using var back = new DvrStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { { "Dvr:StateRoot", state }, { "Dvr:MediaRoot", media } }).Build());
            Require(back.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE id='soon'") == 1, "it wasn't put back");
            // Choosing a folder later doesn't hide what is already there.
            var before = Names(back);
            AppSettings.Save(state, media, Changes(new { BackupFolder = Path.Combine(Path.GetDirectoryName(state)!, "copies") }));
            Require(OwnBackups.Make(back, DateTimeOffset.UtcNow.AddMinutes(1), byHand: true) is null && Names(back).Length == before.Length + 1 && !before.Except(Names(back)).Any(), "earlier ones are out of sight");
        }));
        yield return ("backup-by-hand-can-be-put-back-while-the-backup-drive-is-away", () => WithStore((store, now) =>
        {
            Require(OwnBackups.Make(store, DateTimeOffset.UtcNow.AddDays(-1), byHand: true) is null, "no backup by hand");
            var name = JsonSerializer.SerializeToElement(OwnBackups.Report(store)).GetProperty("items")[0].GetProperty("name").GetString()!;
            var folder = Path.Combine(Path.GetDirectoryName(store.StateRoot)!, "copies");
            AppSettings.Save(store.StateRoot, store.MediaRoot, Changes(new { BackupFolder = folder })); Directory.Delete(folder, true);
            Require(Refused(() => OwnBackups.Prepare(store, name, DateTimeOffset.UtcNow)) == "", "it is on this computer and still can't be used");
            Require(!Directory.Exists(folder) && JsonSerializer.SerializeToElement(OwnBackups.Report(store)).GetProperty("items").GetArrayLength() == 2, "what was there before wasn't kept");
        }));
        yield return ("own-backup-restores-with-one-step-and-can-be-undone", () => WithStore((store, now) =>
        {
            var state = store.StateRoot; var media = store.MediaRoot; var folder = Path.Combine(Path.GetDirectoryName(state)!, "copies");
            AppSettings.Save(state, media, Changes(new { BackupFolder = folder, PlexToken = "old-token", MaxConcurrentIngests = 2 }));
            store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','fixture','old-password',1,1)");
            store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version) VALUES('w','u',1,'g','c','Judge','judge','auto',1)");
            Job(store, "soon", "c", now - 7_200_000, now - 3_600_000); Job(store, "later", "c", now + 7_200_000, now + 9_000_000);
            Provider(store, "s", "P", "https://synthetic.invalid/old.m3u", "https://synthetic.invalid/guide.xml");
            var key = store.Secrets.GetCatalogIdentityKey(true);
            Require(OwnBackups.Make(store, DateTimeOffset.UtcNow.AddDays(-1)) is null, "no backup");
            var name = Path.GetFileName(Directory.GetFiles(folder).Single());

            // Since then: another password, a new link, a dropped series, a recording and other settings.
            store.Db.Execute("UPDATE users SET password_hash='new-password',auth_version=2"); store.Db.Execute("DELETE FROM series_subscriptions");
            store.Secrets.Put("playlist-s", "https://synthetic.invalid/new.m3u");
            Job(store, "since", "c", now - 3_000_000, now - 1_200_000, "complete");
            AppSettings.Save(state, media, Changes(new { PlexToken = "new-token", MaxConcurrentIngests = 4 }));
            Require(Refused(() => OwnBackups.Prepare(store, "../" + name, DateTimeOffset.UtcNow)) == "backup-not-found", "took a path for a name");
            Require(Refused(() => OwnBackups.Prepare(store, name, DateTimeOffset.UtcNow, () => throw new FindException(409, "restart-recording-now"))) == "restart-recording-now", "restored during a recording");
            Require(AppSettings.WithoutTokens(state).Contains("4") && !File.Exists(Path.Combine(state, "restore", "ready")), "a refused restore left something behind");
            OwnBackups.Prepare(store, name, DateTimeOffset.UtcNow);
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM series_subscriptions") == 0, "changed the database in use");

            DvrStore Start() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { { "Dvr:StateRoot", state }, { "Dvr:MediaRoot", media } }).Build());
            store.Dispose();
            using (var back = Start())
            {
                Require(back.Db.Scalar<string>("SELECT title FROM series_subscriptions WHERE owner_version=(SELECT auth_version FROM users)") == "Judge", "the series isn't back, or stopped");
                Require(back.Db.Scalar<string>("SELECT password_hash FROM users") == "new-password", "the old password is back");
                Require(back.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE id IN ('soon','later')") == 2 && back.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE id='since'") == 0, "not the bookings of then");
                Require(Redo.Wanting(back, now).Count == 0 && back.Db.Scalar<long>("SELECT COUNT(*) FROM redo_bookings WHERE recording_id='r-soon'") == 1, "shows from before would all be recorded again");
                Require(back.Secrets.Get("playlist-s").EndsWith("new.m3u") && back.Secrets.GetCatalogIdentityKey(false).SequenceEqual(key), "links or key are wrong");
                Require(AppSettings.Saved(state, "PlexToken") == "new-token" && AppSettings.Saved(state, "BackupFolder") == folder && AppSettings.WithoutTokens(state).Contains("\"MaxConcurrentIngests\":2"), "settings are wrong");
                Require(File.Exists(Path.Combine(state, "before-restore", "dvr.sqlite3")) && !Directory.Exists(Path.Combine(state, "restore")), "what was there is gone, or leftovers");
                // And back again, from the copy that was made just before.
                var undo = Directory.GetFiles(folder).Select(Path.GetFileName).Where(x => x != name).Order(StringComparer.Ordinal).Last()!;
                OwnBackups.Prepare(back, undo, DateTimeOffset.UtcNow);
            }
            using (var again = Start())
                Require(again.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE id='since'") == 1 && again.Db.Scalar<long>("SELECT COUNT(*) FROM series_subscriptions") == 0, "the restore couldn't be undone");
        }));
        yield return ("half-made-files-from-before-a-restore-are-listed-and-only-deleted-one-by-one", () => WithStore((store, now) =>
        {
            Job(store, "j", "c", now - 7_200_000, now - 3_600_000, "scheduled", title: "Show");
            var id = Guid.NewGuid().ToString("N");
            store.Db.Execute("UPDATE recordings SET id=? WHERE job_id='j'", id);
            var place = Path.Combine(store.MediaRoot, ".working", id, "finalization"); Directory.CreateDirectory(place);
            string[] keys = [Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")];
            File.WriteAllText(Path.Combine(place, $"output.mkv.{keys[0]}.before-restore"), "half");
            File.WriteAllText(Path.Combine(place, $"joined.mkv.{keys[1]}.before-restore"), "other half");
            foreach (var mine in new[] { "output.mkv", "notes.before-restore", $"holiday.mkv.{keys[0]}.before-restore" }) File.WriteAllText(Path.Combine(place, mine), "keep");
            JsonElement Seen(object report) => JsonSerializer.SerializeToElement(report);
            var list = Seen(RestoreLeftovers.List(store));
            Require(list.GetProperty("items").GetArrayLength() == 2 && list.GetProperty("totalBytes").GetInt64() == 14 && list.GetProperty("items")[0].GetProperty("title").GetString() == "Show", "list: " + list);
            Require(Directory.GetFiles(place).Length == 5, "listing deleted something");
            foreach (var wrong in new[] { "output.mkv", "../output.mkv", Guid.NewGuid().ToString("N") })
                Require(GuideMatchTests.Code(() => RestoreLeftovers.Remove(store, wrong)) == "leftover-not-found", "accepted " + wrong);
            Require(Seen(RestoreLeftovers.Remove(store, keys[0])).GetProperty("items").GetArrayLength() == 1 && Directory.GetFiles(place).Length == 4, "not just the one was deleted");
            Require(!File.Exists(Path.Combine(place, $"output.mkv.{keys[0]}.before-restore")) && File.Exists(Path.Combine(place, "output.mkv")), "the wrong file was deleted");
        }));
        foreach (var unplugged in new[] { false, true })
        yield return ("own-backup-restore-finds-what-was-finished-since" + (unplugged ? "-once-the-drive-is-back" : ""), () => WithStore((store, now) =>
        {
            var state = store.StateRoot; var media = store.MediaRoot; var folder = Path.Combine(Path.GetDirectoryName(state)!, "copies");
            AppSettings.Save(state, media, Changes(new { BackupFolder = folder }));
            var drive = OwnedFileDeletion.ReadDirectory(media);
            store.Db.Execute("UPDATE settings SET storage_approved=1,root_volume=?,root_file_id=? WHERE id=1", drive.Volume, drive.FileId);
            // The backup is made while one show is on, one waits to be put together, one is booked and one never recorded.
            var ids = new[] { "on", "pieces", "booked", "never" }.ToDictionary(x => x, _ => Guid.NewGuid().ToString("N"));
            foreach (var (name, id) in ids)
            {
                Job(store, name, "c", now - 7_200_000, now - 3_600_000, name switch { "on" => "recording", "pieces" => "partial", _ => "scheduled" }, title: "Show");
                store.Db.Execute("UPDATE jobs SET recording_id=? WHERE id=?", id, name);
                store.Db.Execute("UPDATE recordings SET id=? WHERE job_id=?", id, name);
            }
            store.Db.Execute("UPDATE jobs SET reason='feed-fallback-segment-playback' WHERE id='pieces'");
            Require(OwnBackups.Make(store, DateTimeOffset.UtcNow.AddDays(-1)) is null, "no backup");
            var copy = Path.GetFileName(Directory.GetFiles(folder).Single());
            Directory.CreateDirectory(Path.Combine(media, "Other"));
            string Finished(string name, string end) { var file = $"Other/Show - {ids[name][..8]}{end}.mkv"; File.WriteAllText(Path.Combine(media, file), "finished " + name); return file; }
            string on = Finished("on", ""), pieces = Finished("pieces", " (Partial)"), booked = Finished("booked", "");
            Finished("on", " (Commercials removed)");
            File.WriteAllText(Path.Combine(media, "Other", "holiday.mkv"), "mine");
            var half = Path.Combine(media, ".working", ids["never"], "finalization", "joined.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(half)!); File.WriteAllText(half, "half made");

            OwnBackups.Prepare(store, copy, DateTimeOffset.UtcNow);
            // The DVR goes on for a moment between preparing the restore and stopping.
            File.SetLastWriteTimeUtc(half, DateTime.UtcNow);
            store.Dispose();
            DvrStore Start() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { { "Dvr:StateRoot", state }, { "Dvr:MediaRoot", media } }).Build());
            if (unplugged) Directory.Move(media, media + "-away");
            var back = Start();
            try
            {
            if (unplugged)
            {
                Require(back.LookThrough, "it doesn't know there is something to look for");
                back.Dispose(); back = Start(); // Also after another restart.
                OwnBackups.LookThrough(back);
                Require(back.LookThrough && back.Db.Scalar<long>("SELECT COUNT(*) FROM recordings WHERE published_path IS NOT NULL") == 0, "it gave up without the drive");
                // Another, empty folder under the same name isn't the drive either.
                Directory.CreateDirectory(media); OwnBackups.LookThrough(back);
                Require(back.LookThrough, "an empty folder counted as the drive");
                Directory.Delete(media); Directory.Move(media + "-away", media);
                OwnBackups.LookThrough(back);
            }
            Require(!back.LookThrough, "it keeps looking");
            foreach (var (name, path, status) in new[] { ("on", on, "complete"), ("pieces", pieces, "partial"), ("booked", booked, "complete") })
            {
                var row = back.Db.Query("SELECT r.*,j.state,j.reason FROM recordings r JOIN jobs j ON j.id=r.job_id WHERE j.id=?", name).Single();
                var file = OwnedFileDeletion.ReadFile(Path.Combine(media, path));
                Require(row["published_path"] as string == path && row["status"] as string == status && row["state"] as string == status && row["reason"] is null && row["has_media"] is 1L &&
                    row["published_file_id"] as string == file.FileId, $"{name} wasn't recognised: {row["state"]} {row["status"]} {row["published_path"]}");
                Require(back.Db.Scalar<string>("SELECT state FROM finalization_outputs WHERE recording_id=? AND final_relative_path=?", ids[name], path) == "published", name + " isn't known as finished");
            }
            Require(back.Db.Scalar<string>("SELECT state FROM jobs WHERE id='never'") == "scheduled" && back.Db.Scalar<string>("SELECT published_path FROM recordings WHERE job_id='never'") is null, "made up a recording");
            Require(!File.Exists(half) && Directory.GetFiles(Path.GetDirectoryName(half)!).Length == 1, "a half-made file is still in the way, or gone");
            Require(Directory.GetFiles(Path.Combine(media, "Other")).Length == 5, "files changed");
            }
            finally { back.Dispose(); }
        }));
    }
}
