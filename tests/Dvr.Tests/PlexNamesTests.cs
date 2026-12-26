using Dvr.Host;
using static R43Fixture;

internal static class PlexNamesTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("plex-recordings-list-says-what-reached-plex", () => R43Fixture.WithStore((store, _) =>
        {
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,has_media,finished_ms) VALUES('r','j','Show','complete',1,5)");
            string List() => System.Text.Json.JsonSerializer.Serialize(((Microsoft.AspNetCore.Http.IValueHttpResult)RecordingListPages.Recordings(store.Db, null, null, null, null, null)).Value);
            R43Fixture.Require(List().Contains("\"plex_state\":null"), "before Plex is set up: " + List());
            store.Db.Execute("CREATE TABLE plex_exports(recording_id TEXT PRIMARY KEY,state TEXT NOT NULL)");
            store.Db.Execute("INSERT INTO plex_exports VALUES('r','delivered')");
            R43Fixture.Require(List().Contains("\"plex_state\":\"delivered\""), "after delivery: " + List());
        }));
        yield return ("saved-recordings-leave-out-what-has-not-been-recorded", () => WithStore((store, now) =>
        {
            const long hour = 3_600_000;
            Job(store, "later", "a", now + hour, now + 2 * hour);
            Job(store, "dropped", "a", now + hour, now + 2 * hour, "cancelled");
            Job(store, "now", "a", now - hour, now + hour, "recording");
            Job(store, "lost", "a", now - 2 * hour, now - hour, "failed");
            Job(store, "stopped", "a", now - 2 * hour, now - hour, "cancelled"); store.Db.Execute("UPDATE recordings SET has_media=1 WHERE id='r-stopped'");
            Job(store, "stuck", "a", now - 2 * hour, now - hour, "blocked"); store.Db.Execute("UPDATE recordings SET status='growing' WHERE id='r-stuck'");
            string[] List(string? filter) => System.Text.Json.JsonSerializer.SerializeToElement(((Microsoft.AspNetCore.Http.IValueHttpResult)RecordingListPages.Recordings(store.Db, filter, null, null, null, null)).Value)
                .GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetString()!).Order().ToArray();
            Require(List(null).SequenceEqual(["r-lost", "r-now", "r-stopped", "r-stuck"]), string.Join(",", List(null)));
            Require(List("failed").SequenceEqual(["r-lost"]), "the failed filter: " + string.Join(",", List("failed")));
        }));
        const string id = "1a2b3c4d5e6f";
        var at = new DateTimeOffset(2026, 11, 14, 19, 30, 0, TimeSpan.FromHours(-5));
        void Is(string expected, string title, string? category = "tv", long? number = null, string? aired = null, string ending = ".mkv")
        {
            var name = PlexNames.Path(title, id, category, number, aired, at, ending);
            Require(name == expected, $"got {name}, wanted {expected}");
            Require(PlexNames.Valid(name, ending), "own name refused: " + name);
        }
        yield return ("plex-names-shows-and-films", () =>
        {
            Is("Peppa Pig/Season 01/Peppa Pig - S01E09 - 1a2b3c4d.mkv", "Peppa Pig", number: 1009);
            Is("Peppa Pig/Season 12/Peppa Pig - S12E104 - 1a2b3c4d (Partial).mkv", "Peppa Pig", number: 12104, ending: " (Partial).mkv");
            Is("Anna's Inn/Season 2025/Anna's Inn - 2025-03-02 - 1a2b3c4d.mkv", "Anna's Inn", aired: "2025-03-02");
            Is("Anna's Inn/Season 2026/Anna's Inn - 2026-11-14 19 30 00 - 1a2b3c4d.mkv", "Anna's Inn", aired: "2025");
            Is("Alien (1979)/Alien (1979) - 1a2b3c4d.mkv", "Alien", "movie", 1002, "1979");
            Is("Alien (1979)/Alien (1979) - 1a2b3c4d.mkv", "Alien (1979)", "movie", null, "1979-05-25");
            Is("Alien/Alien - 1a2b3c4d.mkv", "Alien", "movie");
        });
        yield return ("plex-names-stay-inside-the-plex-folder", () =>
        {
            Is("NCIS Hawai'i/Season 01/NCIS Hawai'i - S01E02 - 1a2b3c4d.mkv", "NCIS: Hawai'i", number: 1002);
            Is("What Now/Season 01/What Now - S01E02 - 1a2b3c4d.mkv", "What / Now?...", number: 1002);
            Is("Windows/Season 01/Windows - S01E02 - 1a2b3c4d.mkv", "..\\..\\Windows", number: 1002);
            Is("_CON/Season 01/_CON - S01E02 - 1a2b3c4d.mkv", "con".ToUpperInvariant(), number: 1002);
            Is("Recording/Season 01/Recording - S01E02 - 1a2b3c4d.mkv", " ?? ", number: 1002);
            Require(PlexNames.Clean(new string('x', 79) + "\U0001F600").Length == 79, "long title cut in the middle of a character");
            foreach (var bad in new[] { "../x.mkv", "a/../../x.mkv", "a/b/c/d.mkv", "C:/x.mkv", "a\\b.mkv", "/x.mkv", "a./x.mkv", "x.exe" })
                Require(!PlexNames.Valid(bad, ".mkv"), "accepted " + bad);
        });
    }
}
