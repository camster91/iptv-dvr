using Dvr.Host;
using static R43Fixture;

internal static class FeedRelinkTests
{
    // Imports a playlist the way a guide update does, keeping whatever identity the DVR decides on.
    private static void Import(DvrStore store, params (string? Guide, string Name, string Url)[] entries)
    {
        store.Db.Execute("INSERT OR IGNORE INTO sources(id,name,enabled) VALUES('src','Main',1)");
        var m3u = "#EXTM3U\n" + string.Concat(entries.Select(e => $"#EXTINF:-1{(e.Guide is null ? "" : $" tvg-id=\"{e.Guide}\"")},{e.Name}\n{e.Url}\n"));
        var plan = FeedIdentity.Prepare(store, "src", CatalogImporter.ParseM3u(m3u).ToArray(), default);
        store.Db.Transaction(() =>
        {
            FeedIdentity.Publish(store, "src", plan, default);
            store.Db.Execute("UPDATE sources SET catalog_generation=? WHERE id='src'", plan.Generation);
        });
    }

    private static Dictionary<string, string> Active(DvrStore store) => store.Db.Query("SELECT id,stream_ref FROM channels WHERE catalog_state='active'")
        .ToDictionary(r => store.Secrets.Get((string)r["stream_ref"]!), r => (string)r["id"]!);

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("relink-new-password-and-server-keeps-every-channel", () => WithStore((store, _) =>
        {
            Import(store, ("cnn", "US: CNN HD", "https://a.example/live/me/old/1.ts"), ("cnn", "US: CNN HD", "https://a.example/live/me/old/2.ts"), (null, "Local 5", "https://a.example/live/me/old/3.ts"));
            var before = Active(store);
            var secrets = store.Db.Scalar<long>("SELECT COUNT(*) FROM stream_secrets");
            Import(store, ("cnn", "US: CNN HD", "https://b.example/live/me/new/1.ts"), ("cnn", "US: CNN HD", "https://b.example/live/me/new/2.ts"), (null, "Local 5", "https://b.example/live/me/new/3.ts"));
            var after = Active(store);
            for (var i = 1; i <= 3; i++)
                Require(after[$"https://b.example/live/me/new/{i}.ts"] == before[$"https://a.example/live/me/old/{i}.ts"], $"channel {i} lost its bookings");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM channels") == 3, "duplicates made");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM stream_secrets") == secrets, "old links kept");
            // The next ordinary update recognises the new links directly.
            Import(store, ("cnn", "US: CNN HD", "https://b.example/live/me/new/1.ts"), ("cnn", "US: CNN HD", "https://b.example/live/me/new/2.ts"), (null, "Local 5", "https://b.example/live/me/new/3.ts"));
            Require(Active(store).OrderBy(x => x.Key).SequenceEqual(after.OrderBy(x => x.Key)), "second update moved channels");
            // Old and new links side by side are simply more channels, never an error.
            Import(store, ("cnn", "US: CNN HD", "https://b.example/live/me/new/1.ts"), ("cnn", "US: CNN HD", "https://a.example/live/me/old/1.ts"));
            Require(Active(store)["https://b.example/live/me/new/1.ts"] == before["https://a.example/live/me/old/1.ts"] && Active(store).Count == 2, "old link came back wrong");
        }));
        yield return ("relink-shuffled-numbers-follow-the-station", () => WithStore((store, _) =>
        {
            Import(store, ("cnn", "CNN HD", "https://a.example/live/1.ts"), ("tsn", "TSN 1", "https://a.example/live/2.ts"), ("abc", "ABC", "https://a.example/live/3.ts"));
            var before = Active(store);
            Import(store, ("tsn", "TSN 1", "https://a.example/live/1.ts"), ("cnn", "CNN HD", "https://a.example/live/2.ts"), ("abc", "ABC", "https://a.example/live/3.ts"));
            var after = Active(store);
            Require(after["https://a.example/live/2.ts"] == before["https://a.example/live/1.ts"], "CNN bookings now record TSN");
            Require(after["https://a.example/live/1.ts"] == before["https://a.example/live/2.ts"], "TSN bookings now record CNN");
            Require(after["https://a.example/live/3.ts"] == before["https://a.example/live/3.ts"], "untouched channel moved");
            // A number reused for a brand new station while the old one moved away.
            Import(store, ("new", "New Sports", "https://a.example/live/2.ts"), ("cnn", "CNN HD", "https://a.example/live/9.ts"), ("tsn", "TSN 1", "https://a.example/live/1.ts"));
            var third = Active(store);
            Require(third["https://a.example/live/9.ts"] == before["https://a.example/live/1.ts"], "CNN lost");
            Require(!before.ContainsValue(third["https://a.example/live/2.ts"]), "a new station took over an old one's bookings");
        }));
        yield return ("relink-a-followed-series-comes-back-with-its-channel", () => WithStore((store, _) =>
        {
            Import(store, ("cnn", "CNN HD", "https://a.example/live/1.ts"), ("abc", "ABC", "https://a.example/live/3.ts"));
            var before = Active(store)["https://a.example/live/1.ts"];
            store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version) VALUES('w','u',1,'g',?,'T','t','auto',1)", before);
            // The channel is missing from one update and returns at another address in the next.
            Import(store, ("abc", "ABC", "https://a.example/live/3.ts"));
            Import(store, ("cnn", "CNN HD", "https://a.example/live/9.ts"), ("abc", "ABC", "https://a.example/live/3.ts"));
            Require(Active(store)["https://a.example/live/9.ts"] == before, "the followed series stayed behind on the old channel");
        }));
        yield return ("relink-renamed-channels-stay-and-doubt-changes-nothing", () => WithStore((store, _) =>
        {
            Import(store, ("cnn", "CNN HD", "https://a.example/x/one.ts"), ("sky", "Sky", "https://a.example/x/two.ts"), ("sky", "Sky", "https://a.example/x/three.ts"));
            var before = Active(store);
            Import(store, ("cnn", "CNN FHD", "https://a.example/y/one.ts"), ("sky", "Sky", "https://a.example/y/two.ts"), ("sky", "Sky", "https://a.example/y/three.ts"));
            var after = Active(store);
            Require(after["https://a.example/y/one.ts"] == before["https://a.example/x/one.ts"], "renamed copy lost");
            // Two identical entries can't be told apart, so neither is guessed.
            Require(!before.ContainsValue(after["https://a.example/y/two.ts"]) && !before.ContainsValue(after["https://a.example/y/three.ts"]), "guessed between two copies");
            // Same link, new name and listing, nothing else fits: it is the same channel, renamed.
            Import(store, ("cnni", "CNN International", "https://a.example/y/one.ts"));
            Require(Active(store)["https://a.example/y/one.ts"] == before["https://a.example/x/one.ts"], "rename at the same link lost the channel");
        }));
        yield return ("relink-reads-stream-numbers-only", () =>
        {
            Require(FeedRelink.StreamNumber("https://h/live/u/p/123.ts?x=1") == "123" && FeedRelink.StreamNumber("https://h/123") == "123", "number");
            Require(FeedRelink.StreamNumber("https://h/cnn.ts") is null && FeedRelink.StreamNumber("nonsense") is null, "not a number");
        });
    }
}
