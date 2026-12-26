using System.Text.Json;
using Dvr.Host;
using static R43Fixture;

internal static class ChannelsPageTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("channels-group-key-merges-provider-labels", () =>
        {
            Require(StationHealthService.GroupKey("US: ESPN HD (A)") == StationHealthService.GroupKey("ESPN"), "ESPN labels differ");
            Require(StationHealthService.GroupKey("CA| TSN 1 FHD") == StationHealthService.GroupKey("TSN 1"), "TSN labels differ");
            Require(StationHealthService.GroupKey("ESPN") != StationHealthService.GroupKey("ESPN2"), "ESPN2 merged into ESPN");
            Require(StationHealthService.GroupKey("(A)") != "", "empty key");
        });
        yield return ("channels-list-groups-same-station-across-providers", () => WithStore((store, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            SeedSource(store, "a", "Provider A", [("a1", "espn.us", "US: ESPN HD"), ("a2", "espn.us", "US: ESPN FHD"), ("a3", "cnn.us", "US: CNN")],
                [("espn.us", "Game", 10, 60, null), ("cnn.us", "News", 10, 60, null)], now);
            SeedSource(store, "b", "Provider B", [("b1", "ESPN.ca", "ESPN")], [("ESPN.ca", "Game", 10, 60, null)], now);
            store.Db.Execute("UPDATE channels SET enabled=1");
            var json = JsonSerializer.Serialize(StationHealthService.List(store, "espn"));
            using var doc = JsonDocument.Parse(json);
            var groups = doc.RootElement.GetProperty("groups");
            Require(groups.GetArrayLength() == 1, "expected one ESPN group: " + json);
            var group = groups[0];
            Require(group.GetProperty("providers").GetInt32() == 2, "providers: " + json);
            var stations = group.GetProperty("stations");
            Require(stations.GetArrayLength() == 2, "stations: " + json);
            var a = stations.EnumerateArray().Single(s => s.GetProperty("source").GetString() == "Provider A");
            Require(a.GetProperty("feeds").GetArrayLength() == 2, "provider A copies: " + json);
            Require(a.GetProperty("feeds")[0].GetProperty("rank").GetInt32() == 1, "rank: " + json);
        }));
    }
}
