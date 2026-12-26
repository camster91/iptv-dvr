using System.Net;
using System.Text;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static R43Fixture;

internal static class PlexServerTests
{
    private sealed class FakePlex(string folder) : HttpMessageHandler
    {
        internal readonly List<string> Asked = [];
        internal bool Down;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) throw new HttpRequestException("down");
            Require(request.Headers.GetValues("X-Plex-Token").Single() == "key" && !request.RequestUri!.ToString().Contains("key"), "token");
            var path = request.RequestUri!.PathAndQuery;
            if (path != "/library/sections") { Asked.Add(path); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }
            var body = System.Text.Json.JsonSerializer.Serialize(new { MediaContainer = new { Directory = new object[] {
                new { key = "1", type = "movie", Location = new[] { new { path = @"D:\Movies" } } },
                new { key = "2", type = "show", Location = new[] { new { path = folder } } } } } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        internal readonly List<string> Asked = [];
        internal HttpStatusCode? Says = HttpStatusCode.NoContent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Says is not { } status) throw new HttpRequestException("down");
            Require(request.Headers.GetValues("X-Emby-Token").Single() == "key" && request.Headers.GetValues("Authorization").Single() == "MediaBrowser Token=\"key\"" && !request.RequestUri!.ToString().Contains("key"), "token");
            Asked.Add(request.Method + " " + request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("jellyfin-and-emby-are-told-about-new-files", () => WithStore((store, _) =>
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:MediaServerUrl"] = "http://box.example.test:8096/jellyfin", ["Dvr:MediaServerKey"] = "key" }).Build();
            Require(MediaServer.Find(store.StateRoot, new ConfigurationBuilder().Build()) is null, "a server out of nowhere");
            var place = MediaServer.Find(store.StateRoot, config)!;
            var server = new FakeServer();
            using var client = new HttpClient(server);
            var refresh = new LibraryRefresh(store, config, NullLogger<LibraryRefresh>.Instance);
            store.Db.Execute("CREATE TABLE plex_exports(recording_id TEXT PRIMARY KEY,state TEXT,filename TEXT,file_id TEXT)");
            void Tick() => refresh.TellOther(client, place, default).GetAwaiter().GetResult();
            Tick();
            Require(server.Asked.Count == 0, "refreshed with nothing delivered");
            store.Db.Execute("INSERT INTO plex_exports VALUES('r','delivered','Show/Season 01/Show - S01E01 - 1.mkv','A')");
            server.Says = null; Tick();
            server.Says = HttpStatusCode.NoContent; Tick(); Tick();
            Require(server.Asked.SequenceEqual(["POST http://box.example.test:8096/jellyfin/Library/Refresh"]), string.Join(", ", server.Asked));
            MediaServer.State Look() => MediaServer.Check(client, place, default).GetAwaiter().GetResult();
            Require(Look() is MediaServer.State.Fine && server.Asked[^1] == "GET http://box.example.test:8096/jellyfin/System/Info", "check");
            server.Says = HttpStatusCode.Unauthorized; Require(Look() is MediaServer.State.Refused, "a wrong key");
            server.Says = null; Require(Look() is MediaServer.State.Away, "a server that is off");
        }));
        yield return ("plex-refreshes-the-library-that-holds-the-folder", () => WithStore((store, _) =>
        {
            const string root = @"D:\TV\DVR";
            store.Db.Execute("CREATE TABLE plex_exports(recording_id TEXT PRIMARY KEY,state TEXT,filename TEXT,file_id TEXT)");
            foreach (var (folder, times) in new[] { (@"D:\TV\DVR", 1), (@"d:\tv\\", 1), (@"D:\", 1), (@"D:\TV\DVR2", 0), (@"D:\T", 0) })
            {
                store.Db.Execute("DELETE FROM plex_exports");
                var plex = new FakePlex(folder);
                using var client = new HttpClient(plex) { BaseAddress = new Uri("http://127.0.0.1:32400") };
                var refresh = new LibraryRefresh(store, new ConfigurationBuilder().Build(), NullLogger<LibraryRefresh>.Instance);
                void Tick() => refresh.RunOnce(client, root, () => "key", default).GetAwaiter().GetResult();
                Tick();
                Require(plex.Asked.Count == 0, "refreshed with nothing delivered");
                store.Db.Execute("INSERT INTO plex_exports VALUES('r','delivered','Show/Season 01/Show - S01E01 - 1.mkv','A')");
                plex.Down = true;
                try { Tick(); } catch (HttpRequestException) { }
                plex.Down = false;
                Tick(); Tick();
                Require(plex.Asked.Count == times && plex.Asked.All(p => p.StartsWith("/library/sections/2/refresh?path=D%3A")), $"{folder}: {string.Join(", ", plex.Asked)}");
                store.Db.Execute("UPDATE plex_exports SET file_id='B'");
                Tick(); Tick();
                Require(plex.Asked.Count == 2 * times, "a new file under the same name was not noticed");
            }
        }));
        yield return ("plex-token-only-goes-to-this-pc", () =>
        {
            Uri For(string? url) => PlexServer.Address(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:PlexServerUrl"] = url }).Build());
            Require(For("http://localhost:32401").Port == 32401, "own address ignored");
            foreach (var other in new[] { null, "http://plex.example:32400", "https://192.168.1.9:32400", "file:///c:/x", "nonsense" })
                Require(For(other).ToString() == "http://127.0.0.1:32400/", "token could go to " + other);
        });
    }
}
