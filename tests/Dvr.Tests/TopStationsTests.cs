using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class TopStationsTests
{
    private static readonly ProcessSupervisor Supervisor = new();

    private static PlexChannels.Station Station(string name, string key = "", string? group = null, double tier = 1, string? choice = null, bool favourite = false, bool recorded = false, double watched = 0) =>
        new(name + key, "feed", GuideMatch.DisplayName(name), name, group, key, null, choice, favourite, recorded, watched, tier, null);

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("top-stations-lists-hold-a-hundred-each", () =>
        {
            foreach (var country in new[] { "CA", "US", "UK" }) Require(TopStations.Count(country) >= TopStations.PerCountry, $"{country}: {TopStations.Count(country)}");
        });
        yield return ("top-stations-names-from-providers", () =>
        {
            void Is(string country, string name, string? wanted) { var got = TopStations.Find(country, name)?.Entry.Name; Require(got == wanted, $"{name}: {got}, wanted {wanted}"); }
            Is("CA", "CA: CBC Toronto HD", "CBC Toronto"); Is("CA", "CA| CTV ᴴᴰ", "CTV Toronto"); Is("CA", "CBC Vancouver", "CBC Toronto"); Is("CA", "CA EN: GLOBAL TV", "Global Toronto");
            Is("CA", "CTV Drama", "CTV Drama"); Is("CA", "CTV News Channel", "CTV News Channel"); Is("CA", "TSN 1 FHD (A)", "TSN 1"); Is("CA", "Global News BC 1", null);
            Is("US", "US: ABC 7 New York (WABC)", "ABC New York"); Is("US", "USA | FOX NEWS 4K", "Fox News"); Is("US", "US: HBO East", "HBO"); Is("US", "US: HBO West", null); Is("US", "US: ESPN2 HD", "ESPN 2");
            Is("US", "US: NBC Sports Philadelphia", null); Is("US", "USA Network", "USA Network"); Is("US", "A&E", "A&E");
            Is("UK", "UK| BBC ONE FHD", "BBC One"); Is("UK", "UK: ITV1 London", "ITV 1"); Is("UK", "UK: CHANNEL 4 HD", "Channel 4"); Is("UK", "UK: Channel 4 +1", null); Is("UK", "Sky Sports Main Event UHD", "Sky Sports Main Event");
            Is("US", "Some Local Thing", null); Is("US", "HD", null);
        });
        yield return ("top-stations-country-from-tags", () =>
        {
            void Is(string? wanted, string name, string? group = null, string key = "") { var got = TopStations.Country(name, group, key); Require(got == wanted, $"{name}/{group}/{key}: {got}"); }
            Is("CA", "CA: History"); Is("US", "US| History", "UK GENERAL"); Is("UK", "History", "UK | DOCUMENTARY"); Is("CA", "History", null, "History.ca"); Is("US", "History", "UNITED STATES HD"); Is("CA", "TSN", "CANADA SPORTS");
            Is(null, "History", "DOCUMENTARY"); Is(null, "Canal Plus", "FRANCE");
        });
        yield return ("plex-list-order-and-choices", () =>
        {
            var stations = new[]
            {
                Station("UK: BBC One"), Station("CA: CBC"), Station("CA: CBC Toronto FHD", tier: 3), Station("US: ABC"), Station("ABC", group: "AUSTRALIA"), Station("CA: CTV", choice: "remove"),
                Station("FR: Arte", favourite: true), Station("FR: M6", recorded: true), Station("FR: W9", watched: 90), Station("FR: TF1", watched: 300), Station("FR: Quiet"), Station("DE: ZDF", choice: "add")
            };
            var got = string.Join("|", PlexChannels.Choose(stations).Select(c => c.Station.RawName + "=" + c.Why));
            Require(got == "DE: ZDF=added|CA: CBC Toronto FHD=top-ca|US: ABC=top-us|UK: BBC One=top-uk|FR: Arte=favourite|FR: M6=recorded|FR: TF1=watched|FR: W9=watched", got);
        });
        yield return ("plex-list-has-room-for-every-country", () =>
        {
            var stations = Enumerable.Range(0, 600).Select(i => Station($"FR: Station {i}", recorded: true)).Append(Station("UK: BBC One")).ToArray();
            var chosen = PlexChannels.Choose(stations);
            Require(chosen.Count == PlexChannels.MostChannels && chosen[0].Why == "top-uk", $"{chosen.Count} {chosen[0].Why}");
        });
        yield return ("plex-list-add-and-remove", () => WithStore((store, _) =>
        {
            SeedSource(store, "s", "P", [("cbc", "cbc.ca", "CA: CBC"), ("odd", "odd.x", "Fishing 24/7"), ("none", "none.x", "No Listings")],
                [("cbc.ca", "News", 0, 60, null), ("odd.x", "Bass", 0, 60, null)], DateTimeOffset.UtcNow);
            var channels = new PlexChannels(store, new StreamBoard(store), new ConfigurationBuilder().Build(), Supervisor);
            string Guide(string key) => store.Db.Scalar<string>("SELECT id FROM source_guides WHERE guide_key=?", key)!;
            string Names() => string.Join(",", channels.List().Select(c => c.Name));
            Require(Names() == "CBC", "start: " + Names());
            var number = channels.List()[0].Number;
            Require(channels.Pick(Guide("odd.x"), "add") && Names() == "Fishing 24/7,CBC", "added: " + Names());
            Require(channels.Pick(Guide("cbc.ca"), "remove") && Names() == "Fishing 24/7", "removed: " + Names());
            Require(System.Text.Json.JsonSerializer.Serialize(channels.Report()).Contains("\"name\":\"CBC\"}"), "removed station not shown");
            Require(channels.Pick(Guide("cbc.ca"), null) && channels.List().Single(c => c.Name == "CBC").Number == number, "put back under another number");
            Require(!channels.Pick("nothing", "add") && (store.Db.Query("SELECT id FROM source_guides WHERE guide_key='none.x'").Count == 0 || !channels.Pick(Guide("none.x"), "add")), "added a station without listings");
        }));
    }
}
