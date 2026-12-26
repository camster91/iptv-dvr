using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dvr.Host;
using Microsoft.Extensions.Configuration;

internal static class ProviderDispatchAuthorityTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("provider-playlist-dispatch-after-client-await-revocation", () => Run(false));
        yield return ("provider-guide-dispatch-after-client-await-revocation", () => Run(true));
        yield return ("provider-actor-revoked-during-source-await", () => Run(false, true, false));
        yield return ("provider-actor-deleted-during-source-await", () => Run(false, true, true));
        yield return ("provider-incomplete-guide-retries-with-identity", () => RunIncompleteGuide(true).GetAwaiter().GetResult());
        yield return ("provider-still-incomplete-guide-is-not-published", () => RunIncompleteGuide(false).GetAwaiter().GetResult());
        yield return ("provider-capture-redirect-keeps-https", RunCaptureRedirectPolicy);
    }

    private static void RunCaptureRedirectPolicy()
    {
        var source = new Uri("https://provider.example/live");
        var advertised = new Uri("http://cdn.example/video?token=test-value");
        var upgraded = RecorderService.ResolveRedirect(source, advertised, false, out var admission);
        Require(upgraded?.AbsoluteUri == "https://cdn.example/video?token=test-value" &&
            admission == "https-upgrade", "provider-redirect-not-upgraded");
        var customPort = new Uri("http://cdn.example:8443/video");
        Require(RecorderService.ResolveRedirect(source, customPort, false, out _)?.Port == 8443,
            "provider-redirect-port-changed");
        Require(RecorderService.ResolveRedirect(source, new Uri("http://127.0.0.1/video"), false, out _) is null,
            "provider-redirect-loopback-approved");
        Require(RecorderService.ResolveRedirect(source, new Uri("http://user@cdn.example/video"), false, out _) is null,
            "provider-redirect-userinfo-approved");
        var approvedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cdn.example", "127.0.0.1" };
        Require(RecorderService.ResolveRedirect(source, advertised, false, out admission, approvedHosts) == advertised &&
            admission == "approved-provider-http", "approved-provider-http-redirect-not-preserved");
        Require(RecorderService.ResolveRedirect(source, customPort, false, out _, approvedHosts)?.Scheme == Uri.UriSchemeHttps,
            "provider-http-redirect-allowed-on-other-port");
        Require(RecorderService.ResolveRedirect(source, new Uri("http://other.example/video"), false, out _, approvedHosts)?.Scheme == Uri.UriSchemeHttps,
            "unapproved-provider-http-host-allowed");
        Require(RecorderService.ResolveRedirect(source, new Uri("http://127.0.0.1/video"), false, out _, approvedHosts) is null,
            "allowlist-bypassed-loopback-policy");
        var approvedNetwork = IPNetwork.Parse("203.0.113.0/24");
        var rotatedHost = new Uri("http://203.0.113.42/video");
        Require(RecorderService.ResolveRedirect(source, rotatedHost, false, out admission, approvedHosts, approvedNetwork) == rotatedHost &&
            admission == "approved-provider-http", "rotated-provider-host-rejected");
        Require(RecorderService.ResolveRedirect(source, new Uri("http://203.0.114.42/video"), false, out _,
            approvedHosts, approvedNetwork)?.Scheme == Uri.UriSchemeHttps, "provider-network-allowlist-expanded");
    }

    private static async Task RunIncompleteGuide(bool recovery)
    {
        var root = Path.Combine(Scratch, "dvr-incomplete-guide-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Dvr:StateRoot"] = Path.Combine(root, "state"),
            ["Dvr:MediaRoot"] = Path.Combine(root, "media"),
            ["Dvr:AllowSyntheticLoopback"] = "true"
        }).Build();
        try
        {
            using var store = new DvrStore(config);
            await using var provider = new Provider(truncateFirstGuide: true, allowRecovery: recovery);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var playlist = store.Secrets.Put("guide-fixture-playlist", provider.Uri("/playlist.m3u").AbsoluteUri);
            var epg = store.Secrets.Put("guide-fixture-epg", provider.Uri("/guide.xml").AbsoluteUri);
            store.Db.Execute("INSERT INTO sources(id,name,playlist_ref,epg_ref,enabled) VALUES('provider','Fixture',?,?,1)", playlist, epg);
            var importer = new CatalogImporter(store, new SchedulingService(store), config);
            string? error = null;
            try { await importer.ImportAsync("provider", timeout.Token); }
            catch (InvalidOperationException ex) { error = ImportFailure.Code(ex); }
            Require(error == (recovery ? null : "guide-incomplete-xml"), "unexpected-guide-import-result");
            Require(provider.Playlist == 1 && provider.Guide == 2 && provider.IdentityGuide == 1 && provider.Stream == 0, "unexpected-guide-retry-requests");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM guide_airings") == (recovery ? 1 : 0), "unexpected-guide-publication");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static readonly string Scratch = TestFolders.Scratch;
    private sealed class Failure(string code) : Exception(code);
    private static void Require(bool value, string code)
    { if (!value) throw new Failure(code); }

    private static void Run(bool guide, bool sourceAwait = false, bool delete = false)
    {
        try { RunAsync(guide, sourceAwait, delete).GetAwaiter().GetResult(); }
        catch (Failure) { throw; }
        catch (Exception) { throw new Failure("provider-dispatch-fixture-failed"); }
    }

    private static async Task RunAsync(bool guide, bool sourceAwait, bool delete)
    {
        Require(Directory.Exists(Scratch), "provider-owned-scratch-missing");
        var root = Path.GetFullPath(Path.Combine(Scratch, "dvr-provider-dispatch-" + Guid.NewGuid().ToString("N")));
        var names = new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT", "DVR_ALLOW_SYNTHETIC_LOOPBACK", "DVR_TEST_FAKE_SECRET_STORE", "DVR_TEST_SKIP_ACL", "DVR_TEST_FAKE_ACL" };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Dvr:StateRoot"] = Path.Combine(root, "state"),
                ["Dvr:MediaRoot"] = Path.Combine(root, "media"),
                ["Dvr:AllowSyntheticLoopback"] = "true"
            }).Build();
            using var store = new DvrStore(config);
            await using var provider = new Provider();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var factoryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var target = guide ? "/guide.xml" : "/playlist.m3u";
            async Task<HttpClient> CreateClient(Uri uri, bool loopback, TimeSpan timeout, CancellationToken ct)
            {
                factoryEntered.TrySetResult(true);
                // Real SafeHttp DNS validation and pinned-address client construction
                // finish before this controlled client-return await. No request has
                // been dispatched by this client when entered is signalled.
                var client = await SafeHttp.CreateAsync(uri, loopback, timeout, ct);
                try
                {
                    if (uri.AbsolutePath == target)
                    {
                        entered.TrySetResult(true);
                        await release.Task.WaitAsync(ct);
                    }
                    return client;
                }
                catch { client.Dispose(); throw; }
            }

            var userId = Guid.NewGuid().ToString("D");
            // Password authentication is unused; native schema requires a value.
            store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES(?,?,?,1,?)",
                userId, "dispatch-" + userId, "unused-synthetic-fixture-password", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var actor = new MachineControlActor(userId, 1);
            actor.RequireCurrent(store);
            var playlist = store.Secrets.PrepareDatabaseSecret("provider-playlist-" + Guid.NewGuid().ToString("N"), provider.Uri("/playlist.m3u").AbsoluteUri);
            var epg = store.Secrets.PrepareDatabaseSecret("provider-guide-" + Guid.NewGuid().ToString("N"), provider.Uri("/guide.xml").AbsoluteUri);
            store.Db.Transaction(() =>
            {
                store.Secrets.CommitPrepared(playlist);
                store.Secrets.CommitPrepared(epg);
                store.Db.Execute("INSERT INTO sources(id,name,playlist_ref,epg_ref,enabled,version) VALUES('provider','Dispatch fixture',?,?,1,1)", playlist.Reference, epg.Reference);
            });
            foreach (var secret in new[] { playlist, epg })
            {
                var cipher = Convert.FromBase64String(secret.ProtectedBase64);
                Require(cipher.Length >= 20 && (!OperatingSystem.IsWindows() || Convert.ToHexString(cipher.AsSpan(0, 20)) == "01000000D08C9DDF0115D1118C7A00C04FC297EB"), "provider-native-dpapi-required");
            }
            Require(store.Secrets.Get(playlist.Reference) == provider.Uri("/playlist.m3u").AbsoluteUri
                && store.Secrets.Get(epg.Reference) == provider.Uri("/guide.xml").AbsoluteUri, "provider-native-secret-roundtrip-failed");
            var importer = new CatalogImporter(store, new SchedulingService(store), config, CreateClient);
            Task<LocalMcpImportReceipt>? pending = null;
            IDisposable? sourceLease = null;
            try
            {
                if (sourceAwait)
                    sourceLease = await store.LockSourceAsync("provider", cancellation.Token);
                // Direct invocation, with real stored actor and native source secrets.
                pending = importer.ImportForMachineActorAsync(actor, "provider", 1, cancellation.Token);
                if (sourceAwait)
                {
                    // Direct invocation has completed synchronous preflight and is
                    // suspended at the actual source gate owned by this fixture.
                    Require(!pending.IsCompleted, "provider-source-await-not-held");
                    Require(!factoryEntered.Task.IsCompleted, "provider-source-await-entered-factory");
                    Require(provider.Playlist == 0 && provider.Guide == 0
                        && provider.Stream == 0 && provider.Other == 0, "provider-source-await-dispatched");
                    var sourceKeyPath = Path.Combine(store.StateRoot, "secrets", SecretStore.CatalogIdentityReference + ".dpapi");
                    Require(!File.Exists(sourceKeyPath), "provider-source-await-created-key");
                    _ = Fingerprint(store);
                    Require(!store.Db.IsInTransaction, "provider-source-await-held-transaction");
                    var mutationElapsed = Stopwatch.StartNew();
                    var actorChanged = delete
                        ? store.Db.Execute("DELETE FROM users WHERE id=? COLLATE BINARY AND auth_version=1", userId)
                        : store.Db.Execute("UPDATE users SET auth_version=2 WHERE id=? COLLATE BINARY AND auth_version=1", userId);
                    mutationElapsed.Stop();
                    Require(actorChanged == 1 && mutationElapsed.Elapsed <= TimeSpan.FromSeconds(5), "provider-source-await-actor-change-not-prompt");
                    var afterActorChange = Fingerprint(store);
                    Require(!pending.IsCompleted && !factoryEntered.Task.IsCompleted, "provider-source-await-not-retained");
                    var ownedLease = sourceLease;
                    sourceLease = null;
                    ownedLease!.Dispose();
                    LibraryCommandRefusal? sourceRefusal = null;
                    try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (LibraryCommandRefusal error) { sourceRefusal = error; }
                    Require(sourceRefusal is not null && sourceRefusal.Status == 403
                        && sourceRefusal.Code == "machine-actor-revoked", "provider-source-await-refusal-missing");
                    Require(Fingerprint(store) == afterActorChange, "provider-source-await-state-changed");
                    Require(!Directory.Exists(store.MediaRoot), "provider-source-await-created-media");
                    Require(store.Db.Scalar<long>("SELECT (SELECT COUNT(*) FROM jobs)+(SELECT COUNT(*) FROM recordings)+(SELECT COUNT(*) FROM ingest_leases)") == 0,
                        "provider-source-await-created-capture");
                    Require(!File.Exists(sourceKeyPath), "provider-source-await-key-presence-changed");
                    Require(!factoryEntered.Task.IsCompleted, "provider-source-await-entered-factory");
                    Require(provider.Playlist == 0 && provider.Guide == 0
                        && provider.Stream == 0 && provider.Other == 0, "provider-source-await-dispatched");
                    return;
                }
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Require(!pending.IsCompleted, "provider-client-await-not-held");
                Require(provider.Playlist == (guide ? 1 : 0) && provider.Guide == 0
                    && provider.Stream == 0 && provider.Other == 0, "provider-dispatched-before-client-return");
                var keyPath = Path.Combine(store.StateRoot, "secrets", SecretStore.CatalogIdentityReference + ".dpapi");
                Require(File.Exists(keyPath) == guide, "provider-preparation-key-stage-invalid");
                if (guide)
                {
                    var key = store.Secrets.GetCatalogIdentityKey(false);
                    try { Require(key.Length == 32, "provider-native-identity-key-invalid"); }
                    finally { CryptographicOperations.ZeroMemory(key); }
                    var cipher = File.ReadAllBytes(keyPath);
                    Require(cipher.Length >= 20 && (!OperatingSystem.IsWindows() || Convert.ToHexString(cipher.AsSpan(0, 20)) == "01000000D08C9DDF0115D1118C7A00C04FC297EB"), "provider-native-identity-dpapi-required");
                }
                _ = Fingerprint(store);
                Require(!store.Db.IsInTransaction, "provider-client-await-held-transaction");
                var elapsed = Stopwatch.StartNew();
                var changed = store.Db.Execute("UPDATE users SET auth_version=2 WHERE id=? COLLATE BINARY AND auth_version=1", userId);
                elapsed.Stop();
                Require(changed == 1 && elapsed.Elapsed <= TimeSpan.FromSeconds(5), "provider-revocation-not-prompt");
                var afterRevocation = Fingerprint(store);
                release.TrySetResult(true);
                LibraryCommandRefusal? refusal = null;
                try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (LibraryCommandRefusal error) { refusal = error; }
                Require(refusal is not null && refusal.Status == 403 && refusal.Code == "machine-actor-revoked", "provider-revocation-refusal-missing");
                // Check state even on the deliberately unfixed dispatch path before
                // reporting the target HTTP hit as the intended regression failure.
                Require(Fingerprint(store) == afterRevocation, "provider-revocation-state-changed");
                Require(!Directory.Exists(store.MediaRoot), "provider-revocation-created-media");
                Require(store.Db.Scalar<long>("SELECT (SELECT COUNT(*) FROM jobs)+(SELECT COUNT(*) FROM recordings)+(SELECT COUNT(*) FROM ingest_leases)") == 0,
                    "provider-revocation-created-capture");
                Require(File.Exists(keyPath) == guide, "provider-revocation-key-presence-changed");
                Require(provider.Playlist == (guide ? 1 : 0) && provider.Guide == 0
                    && provider.Stream == 0 && provider.Other == 0,
                    "provider-request-dispatched-after-client-await-revocation");
            }
            finally
            {
                var ownedLease = sourceLease;
                sourceLease = null;
                ownedLease?.Dispose();
                release.TrySetResult(true);
                cancellation.Cancel();
                if (pending is not null)
                {
                    try { await pending; }
                    catch (Exception) { /* Assertions above validate the original outcome. */ }
                }
            }
            // Provider disposal drains its owned server before store disposal.
        }
        finally
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, saved[name]);
            var scratchPrefix = Path.GetFullPath(Scratch).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            Require(root.StartsWith(scratchPrefix, StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(root).StartsWith("dvr-provider-dispatch-", StringComparison.Ordinal), "provider-cleanup-root-invalid");
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static string Fingerprint(DvrStore store)
    {
        var schema = store.Db.Query("SELECT type,name,tbl_name,sql FROM sqlite_master ORDER BY type,name")
            .Select(row => JsonSerializer.Serialize(row.OrderBy(p => p.Key, StringComparer.Ordinal))).ToArray();
        var tables = store.Db.Query("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name").Select(row => (string)row["name"]!).ToArray();
        var rows = tables.Select(name => new
        {
            name,
            values = store.Db.Query("SELECT * FROM \"" + name.Replace("\"", "\"\"") + "\"")
                .Select(row => JsonSerializer.Serialize(row.OrderBy(p => p.Key, StringComparer.Ordinal)))
                .OrderBy(value => value, StringComparer.Ordinal).ToArray()
        }).ToArray();
        var entries = new[] { store.StateRoot, store.MediaRoot }.SelectMany((root, index) =>
            !Directory.Exists(root) ? new[] { index + ":absent" } :
            Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(path =>
            {
                var relative = Path.GetRelativePath(root, path);
                if (Directory.Exists(path)) return index + ":directory:" + relative;
                if (index == 0 && relative == ".host.lock") return index + ":lock:" + relative;
                var sqlite = index == 0 && relative is ("dvr.sqlite3" or "dvr.sqlite3-wal" or "dvr.sqlite3-shm");
                return index + ":file:" + relative + ":" + (sqlite ? "logical-snapshot" : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
            })).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        // Private comparison only: never print rows, ciphertext or file names.
        return JsonSerializer.Serialize(new { schema, rows, entries });
    }

    private sealed class Provider : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new(TimeSpan.FromSeconds(25));
        private readonly Task serving;
        private readonly int port;
        private readonly bool truncateFirstGuide, allowRecovery;
        private int playlist, guide, stream, other, identityGuide;
        internal int Playlist => Volatile.Read(ref playlist);
        internal int Guide => Volatile.Read(ref guide);
        internal int Stream => Volatile.Read(ref stream);
        internal int Other => Volatile.Read(ref other);
        internal int IdentityGuide => Volatile.Read(ref identityGuide);
        internal Uri Uri(string path) => new($"http://127.0.0.1:{port}{path}");

        internal Provider(bool truncateFirstGuide = false, bool allowRecovery = false)
        {
            this.truncateFirstGuide = truncateFirstGuide;
            this.allowRecovery = allowRecovery;
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            serving = ServeAsync();
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    using var connection = client.GetStream();
                    using var reader = new StreamReader(connection, Encoding.ASCII, false, 1024, true);
                    var first = await reader.ReadLineAsync(stop.Token);
                    var valid = first is not null && first.Length <= 4096;
                    var headerBytes = first?.Length ?? 0;
                    bool identity = false;
                    while (true)
                    {
                        var line = await reader.ReadLineAsync(stop.Token);
                        if (line is null) { valid = false; break; }
                        headerBytes += line.Length;
                        if (headerBytes > 16384) { valid = false; break; }
                        if (line.Length == 0) break;
                        if (line.StartsWith("Accept-Encoding:", StringComparison.OrdinalIgnoreCase) && line.Contains("identity", StringComparison.OrdinalIgnoreCase)) identity = true;
                    }
                    var parts = first?.Split(' ') ?? Array.Empty<string>();
                    var path = valid && parts.Length == 3 && parts[0] == "GET" && parts[2] == "HTTP/1.1" ? parts[1] : "";
                    string body;
                    var status = "200 OK";
                    var type = "application/octet-stream";
                    switch (path)
                    {
                        case "/playlist.m3u":
                            Interlocked.Increment(ref playlist);
                            type = "audio/x-mpegurl";
                            body = "#EXTM3U\n#EXTINF:-1 tvg-id=\"shared-guide\",First\n" + Uri("/stream-one.ts").AbsoluteUri
                                + "\n#EXTINF:-1 tvg-id=\"shared-guide\",Second\n" + Uri("/stream-two.ts").AbsoluteUri + "\n";
                            break;
                        case "/guide.xml":
                            Interlocked.Increment(ref guide);
                            if (identity) Interlocked.Increment(ref identityGuide);
                            type = "application/xml";
                            var start = DateTimeOffset.UtcNow.AddHours(6);
                            body = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><tv><channel id=\"shared-guide\"><display-name>Fixture</display-name></channel><programme channel=\"shared-guide\" start=\""
                                + start.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000\" stop=\""
                                + start.AddMinutes(30).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
                                + " +0000\"><title>Future fixture</title><category>Series</category></programme></tv>";
                            if (truncateFirstGuide && (!identity || !allowRecovery)) body = "<tv><channel id=\"shared";
                            break;
                        case "/stream-one.ts":
                        case "/stream-two.ts":
                            Interlocked.Increment(ref stream); status = "410 Gone"; body = ""; break;
                        default:
                            Interlocked.Increment(ref other); status = "404 Not Found"; body = ""; break;
                    }
                    var bytes = Encoding.UTF8.GetBytes(body);
                    var headers = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: " + type
                        + "\r\nContent-Length: " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n");
                    await connection.WriteAsync(headers.AsMemory(), stop.Token);
                    await connection.WriteAsync(bytes.AsMemory(), stop.Token);
                    await connection.FlushAsync(stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try { await serving; }
            finally { stop.Dispose(); }
        }
    }
}
