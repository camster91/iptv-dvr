using System.Net;
using System.Net.Sockets;
using System.Text;
using Dvr.Host;
using Microsoft.Extensions.Configuration;

// Shared helpers for the r43 feature tests: a throwaway store and a tiny HTTP server.
internal static class R43Fixture
{
    internal static void WithStore(Action<DvrStore, long> check, Dictionary<string, string?>? extra = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "iptv-dvr-r43-" + Guid.NewGuid().ToString("N"));
        var names = new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT" };
        var saved = names.ToDictionary(x => x, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
            var settings = new Dictionary<string, string?> { { "Dvr:StateRoot", Path.Combine(root, "state") }, { "Dvr:MediaRoot", Path.Combine(root, "media") } };
            if (extra is not null) foreach (var (k, v) in extra) settings[k] = v;
            Directory.CreateDirectory(Path.Combine(root, "media"));
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            using var store = new DvrStore(config);
            check(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        finally
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, saved[name]);
            // On a busy computer Windows can hold on to the folder of a program that has just ended.
            TidyFolder.Remove(root, tries: 75);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // Publishes a provider playlist + guide the same way an import does.
    // feeds: (id, guideKey, name). guide: (guideKey, title, startMinutes, lengthMinutes, episodeKey).
    internal static void SeedSource(DvrStore store, string sourceId, string sourceName, (string Id, string Guide, string Name)[] feeds,
        (string Guide, string Title, int Start, int Length, string? Episode)[] guide, DateTimeOffset now)
    {
        store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES(?,?,1)", sourceId, sourceName);
        var m3u = "#EXTM3U\n" + string.Concat(feeds.Select(f => $"#EXTINF:-1 tvg-id=\"{f.Guide}\",{f.Name}\nhttps://synthetic.invalid/{sourceId}/{f.Id}.ts\n"));
        var items = CatalogImporter.ParseM3u(m3u).ToArray();
        var plan = FeedIdentity.Prepare(store, sourceId, items, default);
        plan = new FeedIdentity.Plan(plan.Generation, plan.Feeds.Select((feed, i) => feed with { Id = feeds[i].Id }).ToArray());
        var staged = GuideCatalog.Stage(guide.Select(g => new CatalogImporter.GuideItem(g.Guide, g.Title, now.AddMinutes(g.Start),
            now.AddMinutes(g.Start + g.Length), g.Episode, "tv")).ToArray(), default);
        store.Db.Transaction(() =>
        {
            FeedIdentity.Publish(store, sourceId, plan, default);
            GuideCatalog.Publish(store.Db, sourceId, plan, staged, now.ToUnixTimeMilliseconds(), default);
            GuideCollisionGuard.Rebuild(store.Db, sourceId, plan.Generation, default);
            store.Db.Execute("UPDATE sources SET catalog_generation=?,last_import_ms=? WHERE id=?", plan.Generation, now.ToUnixTimeMilliseconds(), sourceId);
        });
    }

    // Runs the real guide update against canned answers. guide: XMLTV text by address; an address without an answer fails.
    internal static void Update(DvrStore store, string sourceId, Dictionary<string, string> answers)
    {
        var importer = new CatalogImporter(store, new SchedulingService(store), new ConfigurationBuilder().Build(),
            (_, _, _, _) => Task.FromResult(new HttpClient(new Canned(answers))));
        importer.ImportAsync(sourceId, default).GetAwaiter().GetResult();
    }

    internal static void Provider(DvrStore store, string sourceId, string name, string playlistUrl, string guideUrl) =>
        store.Db.Execute("INSERT INTO sources(id,name,enabled,playlist_ref,epg_ref) VALUES(?,?,1,?,?)", sourceId, name,
            store.Secrets.Put("playlist-" + sourceId, playlistUrl), store.Secrets.Put("epg-" + sourceId, guideUrl));

    internal static string Playlist(params (string? Guide, string Name, string Url)[] entries) =>
        "#EXTM3U\n" + string.Concat(entries.Select(e => $"#EXTINF:-1{(e.Guide is null ? "" : $" tvg-id=\"{e.Guide}\"")},{e.Name}\n{e.Url}\n"));

    internal static string Guide((string Key, string Name)[] stations, params (string Key, string Title, DateTimeOffset Start, int Minutes)[] shows)
    {
        static string At(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyyMMddHHmmss") + " +0000";
        return "<tv>" + string.Concat(stations.Select(s => $"<channel id=\"{s.Key}\"><display-name>{s.Name}</display-name></channel>")) +
            string.Concat(shows.Select(s => $"<programme channel=\"{s.Key}\" start=\"{At(s.Start)}\" stop=\"{At(s.Start.AddMinutes(s.Minutes))}\"><title>{s.Title}</title></programme>")) + "</tv>";
    }

    private sealed class Canned(Dictionary<string, string> answers) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(
            answers.TryGetValue(request.RequestUri!.ToString(), out var text)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    internal static void Job(DvrStore store, string id, string channel, long start, long end, string state = "scheduled", string? programme = null, string? title = null)
    {
        store.Db.Execute("INSERT INTO jobs(id,channel_id,programme_id,title,start_ms,end_ms,state,recording_id,created_ms) VALUES(?,?,?,?,?,?,?,?,?)",
            id, channel, programme ?? "p-" + id, title ?? "Show " + id, start, end, state, "r-" + id, start);
        store.Db.Execute("INSERT INTO recordings(id,job_id,title,status) VALUES(?,?,?,?)", "r-" + id, id, title ?? "Show " + id,
            state switch { "scheduled" or "recording" => "growing", "missed" => "failed", _ => state });
    }

    // Serves one canned HTTP response per connection until disposed.
    internal sealed class TinyServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        internal Uri Url { get; }

        internal TinyServer(int status, string contentType, byte[] body, Uri? location = null)
        {
            listener.Start();
            Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/live/1.ts");
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(stop.Token); } catch { return; }
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            var buffer = new byte[4096];
                            try { _ = await stream.ReadAtLeastAsync(buffer, 1, throwOnEndOfStream: false); } catch { return; }
                            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n{(location is null ? "" : $"Location: {location}\r\n")}Connection: close\r\n\r\n");
                            try { await stream.WriteAsync(head); await stream.WriteAsync(body); await stream.FlushAsync(); } catch { }
                        }
                    });
                }
            });
        }

        public void Dispose() { stop.Cancel(); listener.Stop(); }
    }

    internal static byte[] TransportStream(int packets = 200)
    {
        var bytes = new byte[188 * packets];
        for (var i = 0; i < packets; i++) bytes[i * 188] = 0x47;
        return bytes;
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
