using Dvr.Host;
using static R43Fixture;

internal static class GuideKeptTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases() => [("guide-that-comes-in-nearly-empty-does-not-replace-a-good-one", Kept)];

    private static void Kept() => WithStore((store, now) =>
    {
        const string list = "https://example.test/list", epg = "https://example.test/guide";
        Provider(store, "s", "P", list, epg);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
        var playlist = Playlist(("one", "One", "https://example.test/1.ts"), ("two", "Two", "https://example.test/2.ts"));
        string Shows(int count) => Guide([("one", "One"), ("two", "Two")], Enumerable.Range(0, count).Select(i => (i % 2 == 0 ? "one" : "two", "Show " + i, at.AddMinutes(60 + i / 2 * 30), 30)).ToArray());
        long Known() => store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings WHERE current=1");
        string Try(string? guide)
        {
            var answers = new Dictionary<string, string> { [list] = playlist }; if (guide is not null) answers[epg] = guide;
            try { Update(store, "s", answers); return "ok"; } catch (Exception ex) { return ImportFailure.Code(ex); }
        }
        Require(Try(Shows(200)) == "ok" && Known() == 200, "the good guide didn't load");
        Require(Try(null) != "ok" && Known() == 200, "a failed download lost the guide");
        Require(Try(Shows(200)[..4000]) == "guide-incomplete-xml" && Known() == 200, "half a guide replaced a whole one");
        foreach (var few in new[] { 0, 10 })
            Require(Try(Shows(few)) is var answer && answer == "guide-nearly-empty" && Known() == 200, $"a guide with {few} shows replaced one with 200: {answer}, {Known()}");
        Require(Try(Shows(120)) == "ok" && Known() == 120, "an ordinary smaller guide is refused");
        // Once the old one has run out there is nothing left to protect.
        store.Db.Execute("UPDATE guide_airings SET start_ms=start_ms-864000000,end_ms=end_ms-864000000");
        Require(Try(Shows(2)) == "ok", "a small guide is refused for ever");
    });
}
