using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class PlexEpisodeIndexTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("plex-show-fold-drops-year-and-country", () =>
        {
            Require(PlexEpisodeIndex.ShowFold("The Office (US)") == "the office", "country suffix kept");
            Require(PlexEpisodeIndex.ShowFold("Doctor Who (2005)") == "doctor who", "year suffix kept");
            Require(PlexEpisodeIndex.ShowFold("Law & Order: SVU") == "law & order: svu", "plain title changed");
        });
        yield return ("plex-generic-episode-titles-are-ignored", () =>
        {
            Require(PlexEpisodeIndex.TitleFold("Episode 12") is null, "generic title kept");
            Require(PlexEpisodeIndex.TitleFold("Pilot") == "pilot", "real title dropped");
            Require(PlexEpisodeIndex.TitleFold("  ") is null, "blank kept");
        });
        yield return ("plex-parse-episode-list", () =>
        {
            using var doc = JsonDocument.Parse("""
                {"MediaContainer":{"Metadata":[
                  {"grandparentTitle":"Garden Hour","parentIndex":9,"index":101,"title":"The Hedge"},
                  {"grandparentTitle":"Garden Hour","title":"Special"},
                  {"title":"orphan"}]}}
                """);
            var list = PlexEpisodeIndex.ParseEpisodes(doc.RootElement).ToArray();
            Require(list.Length == 2 && list[0] == new PlexEpisode("Garden Hour", 9, 101, "The Hedge") && list[1].Season == 0, "parse: " + list.Length);
        });
        yield return ("plex-has-by-number-or-title", () => WithStore((store, _) =>
        {
            PlexEpisodeIndex.Replace(store, [new("The Office (US)", 3, 5, "Initiation"), new("Garden Hour", 0, 0, "The Hedge")]);
            Require(PlexEpisodeIndex.Has(store, "The Office", 3005, null), "number match missed");
            Require(!PlexEpisodeIndex.Has(store, "The Office", 3006, null), "wrong number matched");
            Require(PlexEpisodeIndex.Has(store, "The Office", null, "initiation"), "title match missed");
            Require(PlexEpisodeIndex.Has(store, "Garden Hour", null, "The Hedge"), "daily title missed");
            Require(!PlexEpisodeIndex.Has(store, "Garden Hour", 0, null), "season 0 matched by number");
            Require(!PlexEpisodeIndex.Has(store, "Other Show", 3005, "Initiation"), "other show matched");
            Require(store.Db.Scalar<long>("SELECT episodes FROM plex_index_state WHERE id=1") == 2, "state count");
        }));
        yield return ("plex-series-sql-fragment-skips-owned-episodes", () => WithStore((store, _) =>
        {
            PlexEpisodeIndex.Replace(store, [new("Garden Hour", 9, 101, "The Hedge")]);
            bool notInPlex(string show, long? number, string? subtitle) => store.Db.Scalar<long>(
                "SELECT (" + PlexEpisodeIndex.NotInPlex + ") FROM (SELECT ? AS title_fold) w,(SELECT ? AS number) n,(SELECT ? AS subtitle) a",
                show, number, subtitle) == 1;
            Require(!notInPlex("garden hour", 9101, null), "numbered owned episode would record");
            Require(!notInPlex("garden hour", null, "The Hedge"), "titled owned episode would record");
            Require(notInPlex("garden hour", 9102, "Other Case"), "new episode skipped");
            Require(notInPlex("garden hour", null, null), "unidentified airing skipped");
        }));
        yield return ("plex-remake-with-same-number-still-records", () => WithStore((store, _) =>
        {
            PlexEpisodeIndex.Replace(store, [new("Frasier (1993)", 1, 5, "Here's Looking at You"), new("The Office (US)", 3, 5, "Initiation"), new("Unnamed", 1, 1, "Episode 1")]);
            Require(!PlexEpisodeIndex.Has(store, "Frasier", 1005, "The Founders' Society"), "remake episode treated as already in Plex");
            Require(PlexEpisodeIndex.Has(store, "Frasier", 1005, "Here’s Looking at You"), "curly apostrophe broke the match");
            Require(PlexEpisodeIndex.Has(store, "Frasier", 1005, "Episode 5"), "generic guide title blocked the match");
            Require(PlexEpisodeIndex.Has(store, "Frasier", 1005, null), "untitled airing lost its number match");
            Require(PlexEpisodeIndex.Has(store, "The Office", 3005, "Initiation; Grief Counseling"), "double bill not matched");
            Require(PlexEpisodeIndex.Has(store, "Unnamed", 1001, "Real Name"), "unnamed Plex episode lost its number match");
        }));
        yield return ("plex-series-queries-still-run", () => WithStore((store, now) =>
        {
            // The series check and listing queries now include the Plex filter; make sure SQLite accepts them.
            string Const(string name) => (string)typeof(SeriesWatch).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            var rows = store.Db.Query("SELECT a.id,a.episode_key,n.number " + Const("Matching") + Const("Eligible") + " ORDER BY a.start_ms,a.id LIMIT 32", "none", now, now);
            Require(rows.Count == 0, "rows from empty store");
            var watch = new SeriesWatch(store, null!, null!);
            store.Db.Execute("INSERT INTO users(id,username,password_hash,created_ms) VALUES('u','u','x',0)");
            store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version) VALUES('w','u',1,'g','c','T','t','auto',1)");
            store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('c','s','c','C','x',1)");
            Require(watch.Matches("u", "w", 0, "").Count == 0, "matches from empty guide");
        }));
    }
}
