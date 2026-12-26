using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

internal static class PlexExportSmoke
{
    internal static async Task Run(string scratch, string archiveScratch)
    {
        if (Environment.GetEnvironmentVariable("DVR_MEDIA_ROOT") != null || Environment.GetEnvironmentVariable("DVR_STATE_ROOT") != null)
            throw new InvalidOperationException("Smoke requires isolated DVR configuration.");
        var nonce = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetFullPath(scratch), "dvr-plex-test-" + nonce);
        var archive = Path.Combine(Path.GetFullPath(archiveScratch), "dvr-plex-test-" + nonce);
        var media = Path.Combine(root, "media");
        var other = Path.Combine(media, "Other");
        Directory.CreateDirectory(other);
        if (Path.GetPathRoot(root) == Path.GetPathRoot(archive)) throw new ArgumentException("Use two volumes for this test.");
        Directory.CreateDirectory(archive);
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Dvr:StateRoot"] = Path.Combine(root, "state"), ["Dvr:MediaRoot"] = media,
                ["Dvr:PlexExportRoot"] = archive, ["Dvr:PlexExportQuotaBytes"] = "1", ["Dvr:ComskipPath"] = "bundled"
            }).Build();
            using (var store = new DvrStore(config))
            {
                var detector = Path.Combine(root, "detector-fixture.exe");
                File.WriteAllText(detector, "path evidence only; the export worker does not run this file");
                config["Dvr:ComskipPath"] = detector;
                var mediaIdentity = OwnedFileDeletion.ReadDirectory(media);
                store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=1,quota_bytes=1073741824,root_volume=?,root_file_id=? WHERE id=1",
                    mediaIdentity.Volume, mediaIdentity.FileId);
                void Seed(string id, string state, string? filename = null)
                {
                    var relative = "Other/" + (filename ?? id + ".mkv");
                    var path = Path.Combine(media, relative);
                    File.WriteAllText(path, "Original " + id);
                    var identity = OwnedFileDeletion.ReadFile(path);
                    store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media,published_path,published_volume,published_file_id) VALUES(?,?,?,?,1,1,?,?,?)",
                        id, "job-" + id, id, state, relative, identity.Volume, identity.FileId);
                    store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms) VALUES(?,?,?,'published',?,?,?,1,1)",
                        id, ".working/" + id, relative, identity.Volume, identity.FileId, new FileInfo(path).Length);
                }
                void Need(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
                Task RunWorker() => new PlexExportWorker(store, new StorageGate(store), config, NullLogger<PlexExportWorker>.Instance).ExportAsync(default);
                var guideTime = 0;
                (string Id, string Name) SeedAiring(string title, string category, string? key,
                    int? season, int? episode, string? description = null, bool partial = false)
                {
                    var id = Guid.NewGuid().ToString("N");
                    var name = $"{title} - {id[..8]}{(partial ? " (Partial)" : "")}.mkv";
                    Seed(id, partial ? "partial" : "complete", name);
                    var identity = key == null ? "unknown" : "verified";
                    var start = ++guideTime;
                    store.Db.Execute("""
                        INSERT INTO guide_airings(id,guide_id,title,start_ms,end_ms,episode_key,identity,category,
                            metadata_fingerprint,generation,current,season_number,episode_number,description)
                        VALUES(?,'g',?,?,100,?,?,?, ?,1,1,?,?,?)
                        """, id,title,start,key,identity,category,id,season,episode,description);
                    SeriesEpisodeNumbers.Observe(store.Db,id,description,season,episode,key);
                    store.Db.Execute("""
                        INSERT INTO programmes(id,airing_id,channel_id,title,start_ms,end_ms,episode_key,identity,category)
                        VALUES(?,?,'channel',?,?,100,?,?,?)
                        """,id,id,title,start,key,identity,category);
                    store.Db.Execute("""
                        INSERT INTO jobs(id,programme_id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms)
                        VALUES(?,?,'channel',?,?,100,'complete',?,1)
                        ""","job-"+id,id,title,start,id);
                    return (id,name);
                }
                Seed("finished", "partial"); Seed("live", "growing"); Seed("existing", "complete");
                File.WriteAllText(Path.Combine(archive, "existing.mkv"), "Plex owned");
                var cut = Path.Combine(other, "finished" + CommercialRemovalWorker.Suffix);
                File.WriteAllText(cut, "Commercial-free fixture");
                var identity = OwnedFileDeletion.ReadFile(cut);
                store.Db.Execute("INSERT INTO commercial_exports(recording_id,state,relative_path,file_volume,file_id,byte_length,play_tested) VALUES('finished','published',?,?,?,?,1)",
                    "Other/" + Path.GetFileName(cut), identity.Volume, identity.FileId, new FileInfo(cut).Length);
                await RunWorker();
                var published = Path.Combine(archive, "finished.mkv");
                Need(!File.Exists(published), "archive quota was ignored");
                config["Dvr:PlexExportQuotaBytes"] = "1073741824";
                store.Db.Execute("UPDATE settings SET reserve_bytes=? WHERE id=1", long.MaxValue);
                await RunWorker();
                Need(!File.Exists(published), "volume reserve was ignored");
                store.Db.Execute("UPDATE settings SET reserve_bytes=1 WHERE id=1");
                await RunWorker();
                Need(File.ReadAllText(published) == File.ReadAllText(cut) && File.ReadAllText(Path.Combine(other, "finished.mkv")) == "Original finished", "source selection or original preservation");
                Need(!File.Exists(Path.Combine(archive, "live.mkv")) && File.ReadAllText(Path.Combine(archive, "existing.mkv")) == "Plex owned", "growing or foreign item changed");
                Need(store.Db.Scalar<string>("SELECT state FROM plex_exports WHERE recording_id='finished'") == "delivered", "missing receipt");
                Seed("waiting-for-cut", "complete");
                store.Db.Execute("INSERT INTO commercial_exports(recording_id,state) VALUES('waiting-for-cut','writing')");
                await RunWorker();
                var queued = Path.Combine(archive, "waiting-for-cut.mkv");
                Need(File.ReadAllText(queued) == "Original waiting-for-cut", "the full recording waited for its ad-free copy");
                // The ad-free copy arrives while someone watches, then takes over the same name.
                var ready = Path.Combine(other, "waiting-for-cut" + CommercialRemovalWorker.Suffix);
                File.WriteAllText(ready, "No adverts here");
                var readyId = OwnedFileDeletion.ReadFile(ready);
                store.Db.Execute("UPDATE commercial_exports SET state='published',play_tested=1,relative_path=?,file_volume=?,file_id=?,byte_length=? WHERE recording_id='waiting-for-cut'",
                    "Other/" + Path.GetFileName(ready), readyId.Volume, readyId.FileId, new FileInfo(ready).Length);
                string? Swap(string column) => store.Db.Scalar<string>($"SELECT {column} FROM plex_swaps WHERE recording_id='waiting-for-cut'");
                using (new FileStream(queued, FileMode.Open, FileAccess.Read, FileShare.Read)) await RunWorker();
                Need(File.ReadAllText(queued) == "Original waiting-for-cut" && Swap("state") == "moving", "a file being watched was replaced");
                // Power cut between the two renames.
                var asidePath = Path.Combine(archive, Swap("aside")!);
                Directory.CreateDirectory(Path.GetDirectoryName(asidePath)!);
                File.Move(queued, asidePath);
                await RunWorker();
                Need(File.ReadAllText(queued) == "No adverts here" && Swap("state") == "done", "the swap was not finished after a restart");
                Need(File.ReadAllText(Path.Combine(other, "waiting-for-cut.mkv")) == "Original waiting-for-cut" && !File.Exists(asidePath) && Swap("aside") is null, "the full recording must stay, its duplicate must go");
                Need(store.Db.Scalar<long>("SELECT commercial_free FROM plex_exports WHERE recording_id='waiting-for-cut'") == 1 && Directory.GetFiles(archive, ".dvr-*").Length == 0, "receipt or leftovers");
                // Without the DVR's own full copy, the one from Plex is the last one and is kept.
                Seed("last-copy", "complete");
                await RunWorker();
                File.Copy(ready, Path.Combine(other, "last-copy" + CommercialRemovalWorker.Suffix));
                var lastId = OwnedFileDeletion.ReadFile(Path.Combine(other, "last-copy" + CommercialRemovalWorker.Suffix));
                store.Db.Execute("INSERT INTO commercial_exports(recording_id,state,relative_path,file_volume,file_id,byte_length,play_tested) VALUES('last-copy','published',?,?,?,?,1)",
                    "Other/last-copy" + CommercialRemovalWorker.Suffix, lastId.Volume, lastId.FileId, new FileInfo(ready).Length);
                File.WriteAllText(Path.Combine(other, "last-copy.mkv"), "Damaged last-copy");
                await RunWorker(); await RunWorker();
                Need(File.ReadAllText(Path.Combine(archive, "last-copy.mkv")) == "No adverts here" &&
                    File.ReadAllText(Path.Combine(archive, ".dvr-originals", "last-copy.mkv.original")) == "Original last-copy", "the last full copy was lost");
                config["Dvr:ComskipPath"] = "bundled";
                File.Delete(published);
                await RunWorker();
                Need(!File.Exists(published), "Plex-deleted item came back");

                // Model interruption after the copy was sealed but before its atomic rename.
                Seed("restart", "complete");
                await RunWorker();
                var restart = Path.Combine(archive, "restart.mkv");
                var stage = Path.Combine(archive, store.Db.Scalar<string>("SELECT stage FROM plex_exports WHERE recording_id='restart'")!);
                var offline = archive + "-offline";
                Directory.Move(archive, offline);
                try
                {
                    try { await RunWorker(); throw new InvalidOperationException("Missing archive accepted."); }
                    catch (System.ComponentModel.Win32Exception) { }
                    Need(File.Exists(Path.Combine(other, "restart.mkv")), "unavailable drive damaged source");
                }
                finally { Directory.Move(offline, archive); }
                File.Move(restart, stage);
                File.WriteAllText(stage, "partial");
                store.Db.Execute("UPDATE plex_exports SET state='copying',delivered_ms=NULL WHERE recording_id='restart'");
                await RunWorker();
                Need(File.ReadAllText(restart) == "Original restart" && !File.Exists(stage), "partial-copy restart");
                stage = Path.Combine(archive, store.Db.Scalar<string>("SELECT stage FROM plex_exports WHERE recording_id='restart'")!);
                File.Move(restart, stage);
                store.Db.Execute("UPDATE plex_exports SET state='staged',delivered_ms=NULL WHERE recording_id='restart'");
                Seed("wrong-final", "complete");
                store.Db.Execute("INSERT INTO recording_content_reviews(recording_id,reason) VALUES('restart','wrong-programme'),('wrong-final','wrong-programme')");
                await RunWorker();
                Need(!File.Exists(restart) && File.Exists(stage) && !File.Exists(Path.Combine(archive,"wrong-final.mkv")),
                    "held initial export or staged recovery published reviewed content");
                Need(File.ReadAllText(Path.Combine(other,"wrong-final.mkv"))=="Original wrong-final","review changed original");
                store.Db.Execute("UPDATE recording_content_reviews SET reason='reviewed-ok' WHERE recording_id IN ('restart','wrong-final')");
                await RunWorker();
                Need(File.ReadAllText(Path.Combine(archive,"wrong-final.mkv"))=="Original wrong-final","reversed initial hold failed to publish");
                Need(File.ReadAllText(restart) == "Original restart" && !File.Exists(stage), "staged recovery");
                // Crash after rename, then Plex removes that file while the DVR is down.
                store.Db.Execute("UPDATE plex_exports SET state='staged',delivered_ms=NULL WHERE recording_id='restart'");
                File.Delete(restart);
                await RunWorker();
                Need(!File.Exists(restart) && store.Db.Scalar<string>("SELECT state FROM plex_exports WHERE recording_id='restart'") == "delivered", "post-rename recovery reexported");

                var one = SeedAiring("Peppa Pig","tv","xmltv_ns:0.8.",1,9,partial:true);
                var two = SeedAiring("Peppa Pig","tv",null,null,null,"S01 E10 The Museum");
                var movie = SeedAiring("Feature film","movie","xmltv_ns:0.1.",1,2);
                var unknown = SeedAiring("Concert","unknown",null,null,null);
                var ambiguous = SeedAiring("Collision","tv","dd_progid:id1",1,23);
                var rival = SeedAiring("Collision","tv","dd_progid:id2",1,23);
                var revised = SeedAiring("Revised","tv",null,null,null,"S02 E05 Winter");
                var occupied = SeedAiring("Occupied","tv","xmltv_ns:0.1.",1,2);
                var occupiedName = $"Occupied/Season 01/Occupied - S01E02 - {occupied.Id[..8]}.mkv";
                Directory.CreateDirectory(Path.Combine(archive,"Occupied","Season 01"));
                File.WriteAllText(Path.Combine(archive,occupiedName),"Existing numbered file");
                var legacy = SeedAiring("Legacy","tv","xmltv_ns:1.2.",2,3);
                File.WriteAllText(Path.Combine(archive,legacy.Name),"Existing unnumbered file");
                store.Db.Execute("UPDATE series_airing_numbers SET number=2006 WHERE airing_id=?",revised.Id);
                store.Db.Execute("UPDATE guide_airings SET current=0 WHERE id=?",two.Id);
                store.Db.Execute("UPDATE series_airing_numbers SET number=NULL WHERE airing_id=?",two.Id);
                var cutName = Path.GetFileNameWithoutExtension(one.Name) + CommercialRemovalWorker.Suffix;
                var cutPath = Path.Combine(other,cutName);
                File.WriteAllText(cutPath,"Episode nine commercial cut");
                var cutIdentity = OwnedFileDeletion.ReadFile(cutPath);
                store.Db.Execute("INSERT INTO commercial_exports(recording_id,state,relative_path,file_volume,file_id,byte_length,play_tested) VALUES(?,'published',?,?,?,?,1)",
                    one.Id,"Other/"+cutName,cutIdentity.Volume,cutIdentity.FileId,new FileInfo(cutPath).Length);
                var old = SeedAiring("Already delivered","tv",null,null,null);
                await RunWorker();
                string Receipt(string id) => store.Db.Scalar<string>("SELECT filename FROM plex_exports WHERE recording_id=? AND state='delivered'",id)!;
                var oneName = $"Peppa Pig/Season 01/Peppa Pig - S01E09 - {one.Id[..8]} (Partial).mkv";
                var twoName = $"Peppa Pig/Season 01/Peppa Pig - S01E10 - {two.Id[..8]}.mkv";
                Need(Receipt(one.Id)==oneName && File.ReadAllText(Path.Combine(archive,oneName))=="Episode nine commercial cut","numbered partial cut");
                Need(Receipt(two.Id)==twoName && File.Exists(Path.Combine(archive,twoName)),"archived booked episode number");
                Need(File.ReadAllText(Path.Combine(archive,occupiedName))=="Existing numbered file"
                    && File.ReadAllText(Path.Combine(archive,legacy.Name))=="Existing unnumbered file"
                    && Directory.GetFiles(archive,"Legacy*.mkv",SearchOption.AllDirectories).Length==1
                    && store.Db.Scalar<long>("SELECT COUNT(*) FROM plex_exports WHERE recording_id IN (?,?)",occupied.Id,legacy.Id)==0,
                    "foreign files overwritten or duplicated");
                Need(Receipt(movie.Id)=="Feature film/"+movie.Name && File.Exists(Path.Combine(archive,"Feature film",movie.Name)),"film name");
                foreach(var (item,title) in new[]{(unknown,"Concert"),(ambiguous,"Collision"),(rival,"Collision"),(revised,"Revised"),(old,"Already delivered")})
                    Need(System.Text.RegularExpressions.Regex.IsMatch(Receipt(item.Id),$"^{title}/Season 1969/{title} - 1969-12-31 19 00 00 - {item.Id[..8]}[.]mkv$")
                        && File.Exists(Path.Combine(archive,Receipt(item.Id))),"dated name without a trusted episode number: "+Receipt(item.Id));
                var oldName = Receipt(old.Id);
                File.Delete(Path.Combine(archive,twoName));
                store.Db.Execute("INSERT INTO series_airing_numbers(airing_id,number) VALUES(?,1012)",old.Id);
                await RunWorker();
                Need(Receipt(old.Id)==oldName && Directory.GetFiles(archive,"Already delivered*.mkv",SearchOption.AllDirectories).Length==1,"existing export renamed or duplicated");
                Need(!File.Exists(Path.Combine(archive,twoName)) && File.Exists(Path.Combine(other,two.Name)),"deleted episode reexported or original removed");
                await PlexGrowingRecoverySmoke.Run(store,config,archive);
            }
            using var reopened = new DvrStore(config);
            await new PlexExportWorker(reopened, new StorageGate(reopened), config, NullLogger<PlexExportWorker>.Instance).ExportAsync(default);
            if (File.Exists(Path.Combine(archive, "finished.mkv")) || File.Exists(Path.Combine(archive, "restart.mkv")))
                throw new InvalidOperationException("Plex removal did not survive database reopen.");
            Console.WriteLine("PASS cross-volume export and recovery, trusted episode labels, partial and commercial-cut markers, ambiguous and missing metadata, previous receipts and Plex deletions.");
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(archive, true);
        }
    }
}
