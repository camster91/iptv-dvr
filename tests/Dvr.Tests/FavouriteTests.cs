using Dvr.Host;
using static R43Fixture;

internal static class FavouriteTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases() => [("series-favourite-goes-first-when-shows-clash", Favourite)];

    private static void Favourite() => WithStore((store, now) =>
    {
        SeedSource(store, "s", "P", [("a", "a", "One"), ("b", "b", "Two"), ("c", "c", "Three")], [("a", "Quiz", 60, 30, "dd_progid:EP1.1"), ("a", "Quiz", 300, 30, "dd_progid:EP1.1"),
            ("b", "Drama", 60, 30, "dd_progid:EP2.1"), ("a", "Quiz", 600, 30, "dd_progid:EP1.2"), ("b", "Drama", 600, 30, "dd_progid:EP2.2"),
            ("c", "Film", 900, 30, "dd_progid:EP3.1"), ("b", "Drama", 900, 30, "dd_progid:EP2.3")], DateTimeOffset.FromUnixTimeMilliseconds(now));
        var watch = SeriesStationTests.Ready(store, now);
        Require(ExtraTimeTests.Book(store, "Film", "c", 0, 0) is null, "film");
        SeriesSubscription Follow(string title, string feed, bool favourite)
        {
            var rule = watch.Follow("u", new FollowSeries(ExtraTimeTests.Airing(store, title), feed));
            rule = watch.Edit("u", rule.Id, new EditSubscription("auto", rule.Version, 0, 0, Favourite: favourite));
            Require(rule.Favourite == favourite, "the choice wasn't saved");
            return rule;
        }
        void Round() { foreach (var row in watch.Active()) watch.CheckAsync("u", (string)row["id"]!, default).GetAwaiter().GetResult(); }
        string Booked() => string.Join(" ", store.Db.Query("SELECT title,start_ms FROM jobs WHERE state='scheduled' ORDER BY start_ms").Select(r => $"{r["title"]}@{((long)r["start_ms"]! - now) / 60_000}"));
        Follow("Quiz", "a", false);
        Round();
        Require(Booked() == "Quiz@60 Quiz@600 Film@900", "first: " + Booked());
        var drama = Follow("Drama", "b", false);
        Round();
        Require(Booked() == "Quiz@60 Quiz@600 Film@900", "an ordinary show pushed another out: " + Booked());
        watch.Edit("u", drama.Id, new EditSubscription("auto", drama.Version, 0, 0, Favourite: true));
        Require((string)watch.Active()[0]["id"]! == drama.Id, "the favourite isn't looked at first");
        Round();
        // The other show moves to its later showing where it has one. What was booked by hand always stays.
        Require(Booked() == "Drama@60 Quiz@300 Drama@600 Film@900", "favourite: " + Booked());
        Round();
        Require(Booked() == "Drama@60 Quiz@300 Drama@600 Film@900", "it keeps changing: " + Booked());
    });
}
