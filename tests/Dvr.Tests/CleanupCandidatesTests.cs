using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class CleanupCandidatesTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("cleanup-lists-only-watched-and-in-plex", () => WithStore((store, now) =>
        {
            var plex = Path.Combine(store.MediaRoot, "..", "plex"); Directory.CreateDirectory(plex);
            store.Db.Execute("""
                CREATE TABLE IF NOT EXISTS plex_exports(recording_id TEXT PRIMARY KEY,state TEXT NOT NULL,root_volume TEXT NOT NULL,root_id TEXT NOT NULL,
                  filename TEXT NOT NULL,stage TEXT NOT NULL,file_volume TEXT NOT NULL,file_id TEXT NOT NULL,bytes INTEGER NOT NULL,sha256 TEXT,
                  commercial_free INTEGER NOT NULL,delivered_ms INTEGER)
                """);
            void Recording(string id, bool inPlex, bool fileThere, long plexViews, bool keep = false)
            {
                Job(store, id, "c", now - 7_200_000, now - 3_600_000, state: "complete", title: "Show " + id);
                store.Db.Execute("UPDATE recordings SET status='complete',has_media=1,finished_ms=?,keep_flag=? WHERE id=?", now - 3_600_000, keep, "r-" + id);
                store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length) VALUES(?,?,0,0,?,3600,?,1000)",
                    "s-" + id, "r-" + id, ".working/" + id + ".ts", now);
                var file = Path.Combine(plex, id + ".mkv");
                if (fileThere) File.WriteAllText(file, "video");
                var identity = fileThere ? OwnedFileDeletion.ReadFile(file) : new FileIdentity("v", "f");
                if (inPlex) store.Db.Execute("INSERT INTO plex_exports(recording_id,state,root_volume,root_id,filename,stage,file_volume,file_id,bytes,commercial_free) VALUES(?,'delivered','v','i',?,'s',?,?,5,0)", "r-" + id, id + ".mkv", identity.Volume, identity.FileId);
                if (plexViews > 0) CleanupCandidates.NotePlexViews(store, "r-" + id, plexViews);
            }
            Recording("plexwatched", true, true, 1);
            Recording("alsowatched", true, true, 2);
            Recording("unwatched", true, true, 0);
            Recording("notinplex", false, false, 1);
            Recording("filegone", true, false, 1);
            Recording("kept", true, true, 1, keep: true);
            var json = JsonSerializer.Serialize(CleanupCandidates.List(store, plex));
            using var doc = JsonDocument.Parse(json);
            var ids = doc.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Order().ToArray();
            Require(ids.SequenceEqual(new[] { "r-alsowatched", "r-plexwatched" }), "candidates: " + string.Join(",", ids));
            Require(CleanupCandidates.IsCandidate(store, plex, "r-plexwatched"), "candidate rejected");
            Require(!CleanupCandidates.IsCandidate(store, plex, "r-kept"), "kept recording offered");
            Require(!CleanupCandidates.IsCandidate(store, null, "r-plexwatched"), "offered without a Plex folder");
            // A Plex file that was cut short, or swapped for another file with the same name, is not a safe copy.
            Recording("cutshort", true, true, 1);
            Require(CleanupCandidates.IsCandidate(store, plex, "r-cutshort"), "intact copy rejected");
            File.WriteAllText(Path.Combine(plex, "cutshort.mkv"), "vid");
            Require(!CleanupCandidates.IsCandidate(store, plex, "r-cutshort"), "cut-short Plex file trusted");
            Recording("swapped", true, true, 1);
            File.WriteAllText(Path.Combine(plex, "new.tmp"), "other");
            File.Delete(Path.Combine(plex, "swapped.mkv"));
            File.Move(Path.Combine(plex, "new.tmp"), Path.Combine(plex, "swapped.mkv"));
            Require(!CleanupCandidates.IsCandidate(store, plex, "r-swapped"), "replaced Plex file trusted");
            // The list says when Plex only has the version with ads cut out.
            Require(!json.Contains("\"adsRemoved\":true"), "full copy marked as cut");
            store.Db.Execute("UPDATE plex_exports SET commercial_free=1 WHERE recording_id='r-alsowatched'");
            Require(JsonSerializer.Serialize(CleanupCandidates.List(store, plex)).Contains("\"adsRemoved\":true"), "cut copy not marked");
            // Listing deletes nothing.
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings WHERE deletion_state<>'none'") == 0, "listing changed state");
            Require(File.Exists(Path.Combine(plex, "plexwatched.mkv")), "plex file touched");
        }));
        yield return ("cleanup-reads-what-plex-says-was-watched", () => WithStore((store, _) =>
        {
            store.Db.Execute("CREATE TABLE plex_exports(recording_id TEXT PRIMARY KEY,state TEXT NOT NULL,filename TEXT NOT NULL)");
            store.Db.Execute("INSERT INTO plex_exports VALUES('full','delivered','Show/Season 01/Game.mkv'),('busy','copying','Late.mkv')");
            var exports = PlexViews.Exports(store);
            Require(exports.Count == 1 && exports["game.mkv"] == "full", "delivered file not matched by name");
            using var doc = JsonDocument.Parse("""
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"55","viewCount":2,"Media":[{"Part":[{"file":"D:\\Plex\\DVR\\Game.mkv"}]}]},
                  {"ratingKey":"56","Media":[{"Part":[{"file":"D:\\Plex\\DVR\\News.mkv"}]}]}]}}
                """);
            Require(PlexViews.ParseItems(doc.RootElement).SequenceEqual(new PlexViewItem[] { new(@"D:\Plex\DVR\Game.mkv", 2), new(@"D:\Plex\DVR\News.mkv", 0) }), "parse");
        }));
        yield return ("cleanup-delete-respects-late-keep", () => WithStore((store, now) =>
        {
            var root = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE settings SET root_volume=?,root_file_id=? WHERE id=1", root.Volume, root.FileId);
            var folder = Path.Combine(store.MediaRoot, ".working"); Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "a.ts"); File.WriteAllText(file, "video");
            var identity = OwnedFileDeletion.ReadFile(file);
            Job(store, "a", "c", now - 7_200_000, now - 3_600_000, state: "complete");
            // Someone pressed Keep after the cleanup list was read.
            store.Db.Execute("UPDATE recordings SET status='complete',has_media=1,finished_ms=?,keep_flag=1 WHERE id='r-a'", now - 3_600_000);
            store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id) VALUES('s','r-a',0,0,'.working/a.ts',60,?,5,?,?)",
                now, identity.Volume, identity.FileId);
            var retention = new RetentionService(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<RetentionService>.Instance);
            retention.Remove("r-a", keepWins: true);
            Require(File.Exists(file), "kept recording deleted by cleanup");
            Require(store.Db.Scalar<string>("SELECT deletion_state FROM recordings WHERE id='r-a'") == "none", "kept recording marked for deletion");
            store.Db.Execute("UPDATE recordings SET keep_flag=0 WHERE id='r-a'");
            retention.Remove("r-a", keepWins: true);
            Require(!File.Exists(file), "approved delete did nothing");
        }));
    }
}
