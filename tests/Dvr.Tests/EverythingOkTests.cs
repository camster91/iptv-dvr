using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class EverythingOkTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("everything-ok-turns-red-for-each-thing-that-costs-recordings", () => WithStore((store, now) =>
        {
            var storage = new StorageGate(store); const long hour = 3_600_000;
            var plex = EverythingOk.Plex.Fine;
            OkLine Line(string id) => EverythingOk.Lines(store, storage, plex, DateTimeOffset.FromUnixTimeMilliseconds(now)).Single(l => l.Id == id);
            string State(string id) => Line(id).State;

            Require(State("guide") == "bad" && State("disk") == "bad" && State("backup") == "off", "an empty DVR isn't all right");
            SeedSource(store, "s", "P", [("a", "ga", "One"), ("b", "gb", "Two")], [("ga", "Judge", 60, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            store.Db.Execute("UPDATE sources SET playlist_ref='p',epg_ref='e'");
            Require(State("guide") == "ok" && State("feeds") == "ok" && State("bookings") == "ok" && State("recent") == "ok" && State("plex") == "ok", "red while all is well");

            store.Db.Execute("UPDATE sources SET last_import_ms=?", now - 30 * hour); Require(State("guide") == "look", "an old guide is fine");
            store.Db.Execute("INSERT INTO guide_health(source_id,through_ms,usual_ms,checked_ms) VALUES('s',?,?,?)", now - hour, 168 * hour, now); Require(State("guide") == "bad", "a guide that ran out is fine");
            store.Db.Execute("DELETE FROM guide_health"); store.Db.Execute("UPDATE sources SET last_import_ms=NULL"); Require(State("guide") == "bad", "a guide that never came is fine");
            store.Db.Execute("UPDATE sources SET last_import_ms=?", now);

            plex = EverythingOk.Plex.Away; Require(State("plex") == "bad", "Plex is down and green"); plex = EverythingOk.Plex.Unused; Require(State("plex") == "off", "Plex isn't used");

            // One more than the limit is too many.
            for (var i = 0; i < IngestPolicy.Max; i++) Job(store, "j" + i, "a", now + hour, now + 2 * hour);
            Require(State("bookings") == "ok", "the limit itself is too many");
            Job(store, "extra", "b", now + hour, now + 2 * hour); Require(Line("bookings") is { State: "bad" } many && many.Text.Contains("Too much is on at once"), "one over the limit is fine");
            store.Db.Execute("UPDATE jobs SET state='conflict' WHERE id='extra'"); Require(Line("bookings") is { State: "bad" } left && left.Text.Contains("Show extra"), "a refused booking is fine");
            store.Db.Execute("DELETE FROM jobs WHERE id='extra'");

            store.Db.Execute("INSERT INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error) VALUES('x',1,'b',?,0,'dead')", now - hour);
            Require(State("feeds") == "ok", "a dead channel nobody needs is a problem");
            store.Db.Execute("INSERT INTO feed_capture_samples(recording_id,epoch,channel_id,observed_ms,playable_seconds,source_error) VALUES('y',1,'a',?,0,'dead')", now - hour);
            Require(Line("feeds") is { State: "look" } weak && weak.Text.Contains("One"), "a dead channel with bookings is fine");

            Job(store, "lost", "a", now - 3 * hour, now - 2 * hour, "failed"); Require(State("recent") == "bad", "nothing recorded and all is fine");
            Job(store, "kept", "a", now - 5 * hour, now - 4 * hour, "partial"); Require(Line("recent") is { State: "look" } mixed && mixed.Text.Contains("Show lost"), "a lost show is fine");

            store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','fixture','x',1,1)");
            store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version) VALUES('w','u',1,'g','a','Judge','judge','auto',1)");
            Require(Line("bookings") is { State: "ok" } quiet && quiet.Text.Contains("No new episodes found for Judge"), "an idle rule isn't mentioned");
            store.Db.Execute("UPDATE users SET auth_version=2"); Require(Line("bookings") is { State: "bad" } dead && dead.Text.Contains("password"), "a rule that stopped is fine");
        }));
        yield return ("everything-ok-does-not-vouch-for-a-provider-that-is-not-there", () => WithStore((store, now) =>
        {
            OkLine Line(string id) => EverythingOk.Lines(store, new StorageGate(store), EverythingOk.Plex.Unused, DateTimeOffset.FromUnixTimeMilliseconds(now)).Single(l => l.Id == id);
            Require(Line("feeds") is { State: "off" } none && !none.Text.Contains("answering"), "says the provider answers: " + Line("feeds").Text);
        }));
        yield return ("everything-ok-only-calls-gaps-gaps", () => WithStore((store, now) =>
        {
            const long hour = 3_600_000;
            string Text() => EverythingOk.Lines(store, new StorageGate(store), EverythingOk.Plex.Unused, DateTimeOffset.FromUnixTimeMilliseconds(now)).Single(l => l.Id == "recent").Text;
            // Joined after it began: the start is missing, but the feed never dropped.
            Job(store, "late", "a", now - 3 * hour, now - 2 * hour, "partial"); store.Db.Execute("UPDATE recordings SET coverage_uncertain=1");
            Require(Text() == "1 recording saved, 1 incomplete.", Text());
            // Whole, only waiting to be joined into one file.
            Job(store, "whole", "a", now - 3 * hour, now - 2 * hour, "partial"); store.Db.Execute("UPDATE jobs SET reason='adjacent-recording-segment-playback' WHERE id='whole'");
            Require(Text() == "2 recordings saved, 1 incomplete.", Text());
            Job(store, "dropped", "a", now - 3 * hour, now - 2 * hour, "partial"); store.Db.Execute("UPDATE recordings SET gap_count=2,coverage_uncertain=1 WHERE id='r-dropped'");
            Require(Text() == "3 recordings saved, 1 with gaps, 1 incomplete.", Text());
        }));
        yield return ("everything-ok-tells-plex-problems-apart", () => WithStore((store, _) =>
        {
            var folder = Path.Combine(Path.GetDirectoryName(store.StateRoot)!, "plex"); Directory.CreateDirectory(folder);
            string? final = null;
            EverythingOk.Plex Look(string? root, string? url) => EverythingOk.LookAtPlex(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { { "Dvr:PlexExportRoot", root }, { "Dvr:PlexServerUrl", url }, { "Dvr:PlexToken", "synthetic" }, { "Dvr:PlexLibraryFolder", final } }).Build(), default).GetAwaiter().GetResult();
            Require(Look(null, null) == EverythingOk.Plex.Unused && Look(folder + "-gone", null) == EverythingOk.Plex.FolderMissing, "folder states are wrong");
            EverythingOk.Plex Answer(int status, string body) { using var server = new TinyServer(status, "application/json", System.Text.Encoding.UTF8.GetBytes(body)); return Look(folder, server.Url.GetLeftPart(UriPartial.Authority)); }
            var library = System.Text.Json.JsonSerializer.Serialize(new { MediaContainer = new { Directory = new[] { new { key = "1", type = "show", Location = new[] { new { path = folder } } } } } });
            Require(Answer(200, library) == EverythingOk.Plex.Fine, "a good Plex isn't fine");
            Require(Answer(200, library.Replace("plex\"", "other\"")) == EverythingOk.Plex.NoLibrary, "a missing library is fine");
            // Shows that are moved on to another folder: that one has to be in a library, not the DVR's own.
            final = Path.Combine(Path.GetDirectoryName(folder)!, "other") + Path.DirectorySeparatorChar;
            Require(Answer(200, library.Replace("plex\"", "other\"")) == EverythingOk.Plex.Fine, "the final folder isn't looked at");
            Require(Answer(200, library) == EverythingOk.Plex.NoLibrary, "the final folder is in no library and that is fine");
            Require(Look(folder + "-gone", null) == EverythingOk.Plex.FolderMissing, "the DVR's own folder no longer matters");
            final = null;
            Require(Answer(401, "") == EverythingOk.Plex.Refused && Answer(200, "<html>") == EverythingOk.Plex.Away, "a refusal looks fine");
            Require(Look(folder, "http://127.0.0.1:9") == EverythingOk.Plex.Away, "a stopped Plex looks fine");
        }));
    }
}
