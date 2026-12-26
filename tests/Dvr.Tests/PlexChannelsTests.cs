using System.Net;
using System.Xml.Linq;
using Dvr.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class PlexChannelsTests
{
    private static readonly ProcessSupervisor Supervisor = new();

    private static void Seed(DvrStore store) => SeedSource(store, "s", "P",
        [("cbc", "cbc.ca", "CA| CBC Toronto"), ("tsn", "tsn.ca", "CA| TSN"), ("tsnhd", "tsn.ca", "CA| TSN HD"), ("old", "old.ca", "Old Movies"), ("none", "", "No Guide")],
        [("cbc.ca", "News & Weather", -10, 60, null), ("cbc.ca", "Late Show", 50, 60, null), ("tsn.ca", "Game", -10, 120, null), ("old.ca", "Yesterday", -300, 60, null)],
        DateTimeOffset.UtcNow);

    private static PlexRecordingTuner Tuner(DvrStore store, StreamBoard board) =>
        new(store, 5004, new PlexChannels(store, board, new ConfigurationBuilder().Build(), Supervisor));

    private static (int Status, string Body, IHeaderDictionary Headers) Get(PlexRecordingTuner tuner, string path, string address = "127.0.0.1")
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(address);
        ctx.Request.Method = "GET"; ctx.Request.Host = new HostString("127.0.0.1", 5004); ctx.Request.Path = path;
        var body = new MemoryStream();
        ctx.Response.Body = body;
        tuner.Handle(ctx).GetAwaiter().GetResult();
        return (ctx.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()), ctx.Response.Headers);
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("plex-lineup-has-each-station-once-with-a-clean-name", () => WithStore((store, _) =>
        {
            Seed(store);
            var list = new PlexChannels(store, new StreamBoard(store), new ConfigurationBuilder().Build(), Supervisor).List();
            Require(list.Select(c => c.Name).Order().SequenceEqual(new[] { "CBC Toronto", "TSN" }), "stations: " + string.Join(", ", list.Select(c => c.Name)));
            Require(list.All(c => c.Number > 100) && list.Select(c => c.Number).Distinct().Count() == 2, "numbers");
        }));
        yield return ("plex-lineup-fills-as-soon-as-channels-are-loaded", () => WithStore((store, _) =>
        {
            var channels = new PlexChannels(store, new StreamBoard(store), new ConfigurationBuilder().Build(), Supervisor);
            Require(channels.List().Count == 0, "channels out of nowhere");
            Seed(store);
            Require(channels.List().Count == 2, "still the empty list from before the channels were loaded");
        }));
        yield return ("plex-tuner-answers-home-devices-only-when-allowed", () => WithStore((store, _) =>
        {
            Seed(store);
            var board = new StreamBoard(store);
            (int Status, string Body) Ask(bool home, string from, string host)
            {
                var ctx = new DefaultHttpContext();
                ctx.Connection.RemoteIpAddress = IPAddress.Parse(from);
                ctx.Request.Method = "GET"; ctx.Request.Host = new HostString(host, 5004); ctx.Request.Path = "/discover.json";
                var body = new MemoryStream(); ctx.Response.Body = body;
                new PlexRecordingTuner(store, 5004, new PlexChannels(store, board, new ConfigurationBuilder().Build(), Supervisor), home ? new HashSet<string>() : null).Handle(ctx).GetAwaiter().GetResult();
                return (ctx.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()));
            }
            Require(Ask(false, "192.168.1.5", "192.168.1.9").Status != 200, "another device got in by default");
            Require(Ask(true, "192.168.1.5", "192.168.1.9") is (200, var body) && body.Contains("http://192.168.1.9:5004/lineup.json"), "Plex at home was refused, or sent to the wrong address");
            Require(Ask(true, "8.8.8.8", "192.168.1.9").Status != 200, "a stranger got in");
            Require(Ask(true, "192.168.1.5", "evil.example").Status != 200, "another website's name was accepted");
        }));
        yield return ("plex-channel-numbers-never-move", () => WithStore((store, _) =>
        {
            Seed(store);
            PlexChannels Channels() => new(store, new StreamBoard(store), new ConfigurationBuilder().Build(), Supervisor);
            var before = Channels().List().ToDictionary(c => c.Name, c => c.Number);
            SeedSource(store, "t", "Q", [("abc", "abc.us", "ABC")], [("abc.us", "Film", -10, 60, null)], DateTimeOffset.UtcNow);
            var guide = store.Db.Scalar<string>("SELECT id FROM source_guides WHERE guide_key='abc.us'");
            store.Db.Execute("INSERT INTO guide_favorites(user_id,guide_id,is_favorite,version) VALUES('u',?,1,1)", guide);
            var after = Channels().List();
            Require(after.Any(c => c.Name == "ABC"), "favourite not listed");
            Require(before.All(b => after.Single(c => c.Name == b.Key).Number == b.Value), "a channel changed number");
        }));
        yield return ("plex-lineup-keeps-within-what-plex-accepts", () => WithStore((store, _) =>
        {
            var feeds = Enumerable.Range(0, 520).Select(i => ($"c{i}", $"k{i}", $"Station {i}")).ToArray();
            SeedSource(store, "s", "P", feeds, feeds.Select(f => (f.Item2, "Show", -10, 60, (string?)null)).ToArray(), DateTimeOffset.UtcNow);
            store.Db.Execute("INSERT INTO guide_favorites(user_id,guide_id,is_favorite,version) SELECT 'u',id,1,1 FROM source_guides");
            var list = new PlexChannels(store, new StreamBoard(store), new ConfigurationBuilder().Build(), Supervisor).List();
            Require(list.Count == PlexChannels.MostChannels && PlexChannels.MostChannels < 480, "count " + list.Count);
        }));
        yield return ("plex-tuner-serves-channels-and-their-guide", () => WithStore((store, _) =>
        {
            Seed(store);
            var tuner = Tuner(store, new StreamBoard(store));
            var lineup = System.Text.Json.JsonDocument.Parse(Get(tuner, "/lineup.json").Body).RootElement;
            Require(lineup.GetArrayLength() == 3 && lineup[0].GetProperty("GuideNumber").GetString() == "1", "lineup " + lineup);
            var cbc = lineup.EnumerateArray().Single(x => x.GetProperty("GuideName").GetString() == "CBC Toronto");
            var number = cbc.GetProperty("GuideNumber").GetString();
            Require(cbc.GetProperty("URL").GetString() == "http://127.0.0.1:5004/auto/v" + number, "address");
            var guide = XDocument.Parse(Get(tuner, "/guide.xml").Body).Root!;
            var channel = guide.Elements("channel").Single(c => c.Elements("display-name").Any(n => n.Value == "CBC Toronto"));
            Require(channel.Elements("display-name").Any(n => n.Value == number), "number missing from guide");
            var titles = guide.Elements("programme").Where(p => p.Attribute("channel")!.Value == channel.Attribute("id")!.Value).Select(p => p.Element("title")!.Value).ToArray();
            Require(titles.SequenceEqual(new[] { "News & Weather", "Late Show" }), "programmes " + string.Join(", ", titles));
            Require(guide.Elements("channel").Count() == 3, "recording channel missing from guide");
            foreach (var path in new[] { "/lineup.json", "/lineup.xml", "/guide.xml", "/discover.json" })
                Require(!Get(tuner, path).Body.Contains("synthetic.invalid"), "provider address shown in " + path);
            Require(Get(tuner, "/lineup.json", "192.168.1.20").Status == 403, "served to another machine");
            Require(Get(tuner, "/auto/v999").Status == 404, "unknown channel");
        }));
        yield return ("plex-channel-refused-when-every-stream-is-used", () => WithStore((store, _) =>
        {
            Seed(store);
            var board = new StreamBoard(store);
            using var other = board.TryOpen(StreamKind.Plex, "cbc", "", null, default);
            var tuner = Tuner(store, board);
            var number = new PlexChannels(store, board, new ConfigurationBuilder().Build(), Supervisor).List()[0].Number;
            var reply = Get(tuner, "/auto/v" + number);
            Require(reply.Status == 503 && reply.Headers["X-HDHomeRun-Error"].ToString().StartsWith("805"), "status " + reply.Status);
            Require(board.Used == 1, "stream leaked");
        }));
        yield return ("plex-channel-that-cannot-open-gives-its-stream-back", () => WithStore((store, _) =>
        {
            Seed(store);
            var board = new StreamBoard(store);
            var tuner = Tuner(store, board);
            var number = new PlexChannels(store, board, new ConfigurationBuilder().Build(), Supervisor).List()[0].Number;
            var reply = Get(tuner, "/auto/v" + number);
            Require(reply.Status == 503 && reply.Headers["X-HDHomeRun-Error"].ToString().StartsWith("807"), "status " + reply.Status);
            Require(board.Used == 0, "stream leaked");
        }));
        yield return ("plex-channels-can-be-turned-off", () => WithStore((store, _) =>
        {
            Seed(store);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:PlexChannels"] = "false" }).Build();
            var tuner = new PlexRecordingTuner(store, 5004, new PlexChannels(store, new StreamBoard(store), config, Supervisor));
            Require(System.Text.Json.JsonDocument.Parse(Get(tuner, "/lineup.json").Body).RootElement.GetArrayLength() == 1, "channels still listed");
        }));
    }
}
