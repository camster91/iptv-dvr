using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Dvr.Host;

internal static class FeedIdentityTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("feed-attribute-case-compatibility", CaseInsensitiveAttributes);
        yield return ("feed-full-url-separates-shared-guide-and-is-stable", () =>
        {
            var text = Playlist(Entry("shared", "HD", "https://fixture.invalid/live.ts?auth=a&quality=hd"), Entry("shared", "FHD", "https://fixture.invalid/live.ts?auth=a&quality=fhd"));
            var first = CatalogImporter.ParseM3u(text).ToArray();
            var again = CatalogImporter.ParseM3u(text).ToArray();
            Require(first.Length == 2, "Both shared-guide presentations must parse");
            Require(first[0].Key != first[1].Key, "Distinct full URLs sharing a guide require distinct physical keys");
            Require(first.Select(x => x.Key).SequenceEqual(again.Select(x => x.Key)), "Physical keys must be stable across parses");
        });
        yield return ("feed-identical-url-aliases-share-key-without-dropping-presentations", () =>
        {
            const string url = "https://fixture.invalid/live.ts?auth=a&quality=hd";
            var items = CatalogImporter.ParseM3u(Playlist(Entry("shared", "Original HD", url), Entry("shared", "Alias HD", url, "Alias group"))).ToArray();
            Require(items.Length == 2, "All presentations must remain parseable");
            Require(items[0].Key == items[1].Key, "An identical full URL must have one physical key");
            Require(items[0].Name == "Original HD" && items[1].Name == "Alias HD", "Presentation names must survive");
            var renamed = CatalogImporter.ParseM3u(Playlist(Entry("shared", "Renamed", url))).Single();
            Require(renamed.Key == items[0].Key, "Name and group changes must not change physical identity");
            var noGuide = CatalogImporter.ParseM3u(Playlist(Entry(null, "Unguided original", url), Entry(null, "Unguided alias", url))).ToArray();
            Require(noGuide.Length == 2 && noGuide[0].Key == noGuide[1].Key && noGuide[0].Key == items[0].Key, "Physical identity must not depend on guide or display name");
        });
        yield return ("feed-auth-quality-and-query-order-remain-significant", () =>
        {
            var urls = new[] { "https://fixture.invalid/live.ts?auth=a&quality=hd", "https://fixture.invalid/live.ts?auth=b&quality=hd", "https://fixture.invalid/live.ts?auth=a&quality=fhd", "https://fixture.invalid/live.ts?quality=hd&auth=a", "https://other.invalid/live.ts?auth=a&quality=hd", "https://fixture.invalid/other.ts?auth=a&quality=hd" };
            var items = CatalogImporter.ParseM3u(Playlist(urls.Select(u => Entry("shared", "Same", u)).ToArray())).ToArray();
            Require(items.Length == urls.Length, "Every URL variant must parse");
            Require(items.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() == urls.Length, "Full URL identity must retain authentication, quality, query order, host and path");
            Require(items.Select(x => x.Url).SequenceEqual(urls), "Parser must retain exact trimmed URL tokens");
        });
        yield return ("feed-raw-group-language-and-advertised-quality-survive", () =>
        {
            var item = CatalogImporter.ParseM3u("#EXTM3U\n#EXTINF:-1 tvg-id=\"shared\" group-title=\"News, East\" tvg-language=\"fr-CA\" tvg-quality=\"FHD\",Fixture FHD\nhttps://fixture.invalid/live.ts\n").Single();
            Require(item.GuideId == "shared", "Guide metadata must survive");
            Require(Read(item, "GroupTitle") == "News, East", "Raw group-title must be preserved");
            Require(Read(item, "Language") == "fr-CA", "Raw programming language must be preserved");
            Require(Read(item, "AdvertisedQuality") == "FHD", "Advertised quality must be preserved as metadata");
            Require(string.IsNullOrEmpty(Read(item, "Codec")), "FHD must not invent a codec");
            var missing = CatalogImporter.ParseM3u(Playlist(Entry(null, "Fixture HD", "https://fixture.invalid/missing.ts"))).Single();
            Require(Read(missing, "GroupTitle") is null && Read(missing, "Language") is null && Read(missing, "AdvertisedQuality") is null, "Absent attributes must remain missing; display-name HD is not measured metadata");
        });
        yield return ("feed-quoted-attribute-commas-and-display-commas", () =>
        {
            var item = CatalogImporter.ParseM3u("#EXTM3U\n#EXTINF:-1 tvg-id=\"shared\" group-title=\"News, East\",Fixture, East HD\nhttps://fixture.invalid/live.ts\n").Single();
            Require(item.Name == "Fixture, East HD", "The first comma outside quotes separates the complete display name");
        });
    }

    internal static void CaseInsensitiveAttributes()
    {
        var item = CatalogImporter.ParseM3u("#EXTM3U\n#EXTINF:-1 TVG-ID=\"shared\" GROUP-TITLE=\"News\" TVG-LANGUAGE=\"en-CA\" TVG-QUALITY=\"HD\",Fixture\nhttps://fixture.invalid/live.ts\n").Single();
        Require(item.GuideId == "shared" && Read(item,"GroupTitle") == "News" && Read(item,"Language") == "en-CA" && Read(item,"AdvertisedQuality") == "HD", "Case-insensitive M3U attribute compatibility must be retained");
    }

    private static string? Read(object value, string property) => value.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(value) as string;
    private static string Playlist(params string[] entries) => "#EXTM3U\n" + string.Join("", entries);
    private static string Entry(string? guide, string name, string url, string? group = null) => "#EXTINF:-1" + (guide is null ? "" : " tvg-id=\"" + guide + "\"") + (group is null ? "" : " group-title=\"" + group + "\"") + "," + name + "\n" + url + "\n";
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
