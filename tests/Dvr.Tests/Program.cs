using System.Net;
using System.Text;
using Dvr.Core;
using Dvr.Host;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

TestFolders.UseRealTemporaryFolder();
HomeTime.Use("America/Toronto"); // The dates in these tests are written for one place.
if (args.Length is 1 or 3 && args[0]=="--catalog-import-benchmark")
{
    if (args.Length==3) CatalogImportBenchmark.Run(int.Parse(args[1]),int.Parse(args[2]));
    else CatalogImportBenchmark.Run();
    return 0;
}

if (args.Length is 2 or 4 && args[0] == "--big-guide-speed")
{
    if (args.Length == 4) BigGuideSpeed.Run(args[1], int.Parse(args[2]), int.Parse(args[3]));
    else BigGuideSpeed.Run(args[1]);
    return 0;
}

if (args.Length == 3 && args[0] == "--plex-export-smoke")
{
    await PlexExportSmoke.Run(args[1], args[2]);
    return 0;
}

if (args.Length == 2 && args[0] == "--ads-accuracy")
{
    AdAccuracy.Run(args[1]);
    return 0;
}

if (args.Length == 6 && args[0] == "--commercial-smoke")
{
    await CommercialRemovalSmoke.Run(args[1], args[2], args[3], args[4], args[5]);
    return 0;
}
if (args.Length >= 7 && args[0] == "--commercial-replay")
{
    await CommercialRemovalSmoke.Replay(args[1], args[2], args[3], args[4], args[5..]);
    return 0;
}
if (args.Length == 6 && args[0] == "--quiet" && args[4].StartsWith("--output-filename=analysis", StringComparison.Ordinal))
    return CommercialRemovalSmoke.SupplyCuts(args[3], args[4], args[5]);

// Private finite child mode must exit before constructing or running the normal suite.
if (args.Length == 1 && args[0] == CaptureOwnershipTests.WaitArgument)
{
    Console.WriteLine("dvr-tests-owned-capture-ready");
    Thread.Sleep(30_000);
    return 0;
}


void WithDisabledSeries(Action<DvrStore, long> check)
{
    var root = Path.Combine(TestFolders.Scratch, "dvr-verify-series-gate-" + Guid.NewGuid().ToString("N"));
    var names = new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT" };
    var saved = names.ToDictionary(x => x, Environment.GetEnvironmentVariable);
    try
    {
        foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        { { "Dvr:StateRoot", Path.Combine(root,"state") }, { "Dvr:MediaRoot", Path.Combine(root,"media") } }).Build();
        using var store = new DvrStore(config);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','fixture',1)");
        store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('c','s','c','Fixture','unused',0)");
        store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,episode_key,identity,category) VALUES('p','c','Fixture series',?,?,'dd_progid:EP.1','verified','tv')",now+3600000,now+3660000);
        check(store,now);
    }
    finally
    {
        foreach(var name in names) Environment.SetEnvironmentVariable(name,saved[name]);
        if(Directory.Exists(root)) Directory.Delete(root,true);
    }
}

var tests = new List<(string Name, Action Test)>
{
    ("remux-progress-renews-stall-timeout-within-total-limit", () =>
    {
        var progress = new RecorderService.RemuxProgress();
        for (var minute=1; minute<=10; minute++)
            Equal(false,progress.Expired(TimeSpan.FromMinutes(minute),minute*50_000_000L));
        Equal(false,progress.Expired(TimeSpan.FromSeconds(719),500_000_000));
        Equal(true,progress.Expired(TimeSpan.FromMinutes(12),499_999_999));
        Equal(true,new RecorderService.RemuxProgress().Expired(TimeSpan.FromMinutes(2),0));
        Equal(true,progress.Expired(TimeSpan.FromHours(1),1_400_000_000));
    }),
    ("native-rpc-reads-require-enrolled-current-actor-and-open-activity", () => WithDisabledSeries((store, now) =>
    {
        store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('actor-1','fixture','unused',7,?)", now);
        var configuration = new ConfigurationBuilder().Build();
        using var dispatch = new NativeRpcReadDispatcher(store, new StorageGate(store),
            new MachineControlActor("actor-1", 7), configuration);
        var response = new byte[NativeRpcReadDispatcher.MaximumResponseBytes];
        Equal(NativeRpcReadDispatcher.Success, dispatch.Dispatch(1, "{}"u8, response, out var length));
        using var capabilities = System.Text.Json.JsonDocument.Parse(response.AsMemory(0, length));
        True(capabilities.RootElement.GetProperty("scope").GetString() == "full-read-only");
        for (uint operation = 2; operation <= 5; operation++)
        {
            Equal(NativeRpcReadDispatcher.Success,
                dispatch.Dispatch(operation, """{"expectedActorUserId":"actor-1"}"""u8, response, out _));
            Equal(NativeRpcReadDispatcher.AccessDenied,
                dispatch.Dispatch(operation, """{"expectedActorUserId":"wrong"}"""u8, response, out _));
        }
        Equal(NativeRpcReadDispatcher.InvalidData,
            dispatch.Dispatch(4, """{"expectedActorUserId":"actor-1","limit":0}"""u8, response, out _));
        Equal(NativeRpcReadDispatcher.NotSupported, dispatch.Dispatch(6, "{}"u8, response, out _));
        var hold = store.Activity.BeginAsync(5000, 5000, CancellationToken.None).GetAwaiter().GetResult();
        try { Equal(NativeRpcReadDispatcher.Busy, dispatch.Dispatch(1, "{}"u8, response, out _)); }
        finally { store.Activity.Release(hold.Id); }
        store.Db.Execute("UPDATE users SET auth_version=8 WHERE id='actor-1'");
        Equal(NativeRpcReadDispatcher.AccessDenied, dispatch.Dispatch(1, "{}"u8, response, out _));
        Equal(5, dispatch.ProjectionCount);
    })),
    ("disabled-preview-cannot-create-series-rule", () => WithDisabledSeries((store, now) =>
    {
        Throws<ScheduleException>(() => new SchedulingService(store).UpsertSeries("p",0,0,now));
        Equal(0L,store.Db.Scalar<long>("SELECT COUNT(*) FROM series_rules"));
        Equal(0L,store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs"));
    })),
    ("disabled-channel-series-materialization-is-read-only", () => WithDisabledSeries((store, now) =>
    {
        store.Db.Execute("INSERT INTO series_rules(id,channel_id,title,pre_padding_seconds,post_padding_seconds,created_ms) VALUES('r','c','Fixture series',0,0,?)",now);
        Equal(0,new SchedulingService(store).MaterializeAll(now));
        Equal(0L,store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs"));
        Equal(0L,store.Db.Scalar<long>("SELECT COUNT(*) FROM series_episode_claims"));
        store.Db.Execute("UPDATE channels SET enabled=1 WHERE id='c'");
        Equal(1,new SchedulingService(store).MaterializeAll(now));
    })),
    ("prepared-secrets-real-dpapi-atomic-restart-and-snapshot", () =>
    {
        var root = Path.Combine(TestFolders.Scratch, "dvr-prepared-" + Guid.NewGuid().ToString("N"));
        var variables = new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT", "DVR_TEST_FAKE_SECRET_STORE", "DVR_ALLOW_SYNTHETIC_LOOPBACK", "DVR_TEST_SOURCE_SNAPSHOT_BARRIER" };
        var saved = variables.ToDictionary(x => x, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, null);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            {
                { "Dvr:StateRoot", Path.Combine(root,"state") }, { "Dvr:MediaRoot", Path.Combine(root,"media") }
            }).Build();
            string reference, legacy;
            const string value = "synthetic-stream-secret-marker";
            using (var store = new DvrStore(config))
            {
                var prepared = store.Secrets.PrepareDatabaseSecret("stream-fixture", value);
                reference = prepared.Reference;
                Equal(0L, store.Db.Scalar<long>("SELECT COUNT(*) FROM stream_secrets"));
                Throws<InvalidOperationException>(() => store.Secrets.CommitPrepared(prepared));
                Throws<InvalidOperationException>(() => store.Db.Transaction(() =>
                {
                    store.Secrets.CommitPrepared(prepared);
                    store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('rolled','s','rolled','Fixture',?,1)", reference);
                    throw new InvalidOperationException("fixture-rollback");
                }));
                Equal(0L, store.Db.Scalar<long>("SELECT COUNT(*) FROM stream_secrets"));
                Equal(0L, store.Db.Scalar<long>("SELECT COUNT(*) FROM channels WHERE id='rolled'"));
                Throws<InvalidOperationException>(() => store.Secrets.Get(reference));
                store.Db.Transaction(() =>
                {
                    store.Secrets.CommitPrepared(prepared);
                    store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('c1','s','one','Fixture',?,1)", reference);
                });
                Equal(value, store.Secrets.Get(reference));
                var encoded = store.Db.Scalar<string>("SELECT protected_base64 FROM stream_secrets WHERE reference=?", reference)!;
                False(encoded.Contains(value, StringComparison.Ordinal));
                var cipher = Convert.FromBase64String(encoded);
                False(Encoding.UTF8.GetString(cipher).Contains(value, StringComparison.Ordinal));
                // On Windows a real DPAPI blob starts with its version and provider GUID, not the synthetic AES format.
                if (OperatingSystem.IsWindows()) Equal("01000000D08C9DDF0115D1118C7A00C04FC297EB", Convert.ToHexString(cipher.AsSpan(0,20)));
                Equal(0, Directory.GetFiles(Path.Combine(store.StateRoot,"secrets"),"stream-*.dpapi").Length);
                legacy = store.Secrets.Put("legacy-fixture", "legacy-value");
                var diagnostic = new SecretStore(Path.Combine(store.StateRoot,"secrets"));
                Equal("legacy-value", diagnostic.Get(legacy));
                Throws<InvalidOperationException>(() => diagnostic.Get(reference));
                Throws<ArgumentException>(() => diagnostic.Get("../outside"));
                Equal(value, store.SnapshotChannelStreamAsync("c1",default).GetAwaiter().GetResult());
                store.DeleteSecretsIfUnreferenced(new[] { reference });
                Equal(value, store.Secrets.Get(reference));
            }
            using (var store = new DvrStore(config))
            {
                Equal(value, store.SnapshotChannelStreamAsync("c1",default).GetAwaiter().GetResult());
                Equal("legacy-value", store.Secrets.Get(legacy));
                var spare = store.Secrets.PrepareDatabaseSecret("stream-spare", "spare-value");
                store.Db.Transaction(() => store.Secrets.CommitPrepared(spare));
                store.Secrets.Delete(spare.Reference);
                Throws<InvalidOperationException>(() => store.Secrets.Get(spare.Reference));
                Equal(value, store.Secrets.Get(reference));
                store.Db.Execute("UPDATE channels SET enabled=0 WHERE id='c1'");
                Throws<InvalidOperationException>(() => store.SnapshotChannelStreamAsync("c1",default).GetAwaiter().GetResult());
                store.Db.Execute("DELETE FROM channels WHERE id='c1'");
                store.DeleteSecretsIfUnreferenced(new[] { reference, reference });
                Equal(0L, store.Db.Scalar<long>("SELECT COUNT(*) FROM stream_secrets"));
                Equal("legacy-value", store.Secrets.Get(legacy));
            }
        }
        finally
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, saved[variable]);
            if (Directory.Exists(root)) Directory.Delete(root,true);
        }
    }),
    ("prepared-secret-snapshot-holds-source-lock", () =>
    {
        var root = Path.Combine(TestFolders.Scratch, "dvr-db-snapshot-" + Guid.NewGuid().ToString("N"));
        var variables = new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT", "DVR_TEST_FAKE_SECRET_STORE", "DVR_ALLOW_SYNTHETIC_LOOPBACK", "DVR_TEST_SOURCE_SNAPSHOT_BARRIER" };
        var saved = variables.ToDictionary(x => x, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable,null);
            Environment.SetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK","true");
            var barrier = Path.Combine(root,"barrier");
            Environment.SetEnvironmentVariable("DVR_TEST_SOURCE_SNAPSHOT_BARRIER",barrier);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            {
                { "Dvr:StateRoot", Path.Combine(root,"state") }, { "Dvr:MediaRoot", Path.Combine(root,"media") }
            }).Build();
            using var store = new DvrStore(config);
            var first = store.Secrets.PrepareDatabaseSecret("stream-first","first-value");
            var second = store.Secrets.PrepareDatabaseSecret("stream-second","second-value");
            store.Db.Transaction(() =>
            {
                store.Secrets.CommitPrepared(first);
                store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('c1','s','one','Fixture',?,1)",first.Reference);
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var snapshot = store.SnapshotChannelStreamAsync("c1",timeout.Token);
            Task? replacement = null;
            try
            {
                True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(barrier,"entered")),TimeSpan.FromSeconds(3)));
                var pendingLock = store.LockSourceAsync("s",timeout.Token);
                False(pendingLock.IsCompleted);
                replacement = ReplaceAsync();
                async Task ReplaceAsync()
                {
                    using var held = await pendingLock;
                    store.Db.Transaction(() =>
                    {
                        store.Secrets.CommitPrepared(second);
                        store.Db.Execute("UPDATE channels SET stream_ref=? WHERE id='c1'",second.Reference);
                    });
                    store.DeleteSecretsIfUnreferenced(new[] { first.Reference });
                }
                File.WriteAllText(Path.Combine(barrier,"release"),"");
                Equal("first-value",snapshot.GetAwaiter().GetResult());
                replacement.GetAwaiter().GetResult();
                Equal("second-value",store.SnapshotChannelStreamAsync("c1",timeout.Token).GetAwaiter().GetResult());
                Throws<InvalidOperationException>(() => store.Secrets.Get(first.Reference));
            }
            finally
            {
                timeout.Cancel();
                try { snapshot.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
                if (replacement is not null) { try { replacement.GetAwaiter().GetResult(); } catch (OperationCanceledException) { } }
            }
        }
        finally
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable,saved[variable]);
            if (Directory.Exists(root)) Directory.Delete(root,true);
        }
    }),
    ("metadata-stream-exact-boundary-and-overflow", () =>
    {
        using var exact = new BoundedMetadataStream(new MemoryStream(new byte[4]), 4, default);
        var buffer = new byte[8];
        Equal(4, exact.Read(buffer, 0, buffer.Length));
        Equal(0, exact.ReadAsync(buffer.AsMemory()).AsTask().GetAwaiter().GetResult());
        using var over = new BoundedMetadataStream(new MemoryStream(new byte[5]), 4, default);
        Throws<InvalidOperationException>(() => over.ReadAsync(buffer.AsMemory()).AsTask().GetAwaiter().GetResult());
    }),
    ("metadata-stream-cancellation", () =>
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        using var input = new BoundedMetadataStream(new MemoryStream(new byte[4]), 4, cancellation.Token);
        Throws<OperationCanceledException>(() => input.ReadExactly(new byte[4]));
        Throws<OperationCanceledException>(() => input.ReadAsync(new byte[4].AsMemory()).AsTask().GetAwaiter().GetResult());
    }),
    ("xmltv-stream-filter-adjacency-and-limit", () =>
    {
        const string xml = "<tv><programme channel='other'/><programme channel='c' start='20261016100000 +0000' stop='20261016110000 +0000'><title>First</title></programme><programme channel='other'><title>Ignored</title></programme><programme channel='c' start='20261016110000 +0000' stop='20261016120000 +0000'><title>Second</title></programme></tv>";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var selected = new HashSet<string>(StringComparer.Ordinal) { "c" };
        var result = CatalogImporter.ParseXmlTvAsync(input, selected, default).GetAwaiter().GetResult();
        Equal(2, result.Length); Equal("First", result[0].Title); Equal("Second", result[1].Title);
    }),
    ("xmltv-ignores-doctype-and-rejects-entities-and-non-xmltv", () =>
    {
        const string declared = "<?xml version='1.0'?><!DOCTYPE tv SYSTEM 'xmltv.dtd'><tv><programme channel='c' start='20261016100000 +0000' stop='20261016110000 +0000'><title>Guide</title></programme></tv>";
        using var dtd = new MemoryStream(Encoding.UTF8.GetBytes(declared));
        Equal("Guide", CatalogImporter.ParseXmlTvAsync(dtd, new HashSet<string> { "c" }, default).GetAwaiter().GetResult().Single().Title);
        using var syncDtd = new MemoryStream(Encoding.UTF8.GetBytes(declared));
        Equal("Guide", CatalogImporter.ParseXmlTv(syncDtd).Single().Title);
        using var entity = new MemoryStream(Encoding.UTF8.GetBytes("<!DOCTYPE tv [<!ENTITY x 'invalid'>]><tv>&x;</tv>"));
        Throws<System.Xml.XmlException>(() => CatalogImporter.ParseXmlTvAsync(entity, new HashSet<string>(), default).GetAwaiter().GetResult());
        using var html = new MemoryStream(Encoding.UTF8.GetBytes("<html><body>Access denied</body></html>"));
        Throws<System.Xml.XmlException>(() => CatalogImporter.ParseXmlTvAsync(html, new HashSet<string>(), default).GetAwaiter().GetResult());
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("<tv><programme channel='other'/></tv>"));
        Throws<OperationCanceledException>(() => CatalogImporter.ParseXmlTvAsync(input, new HashSet<string>(), cancellation.Token).GetAwaiter().GetResult());
    }),
    ("xmltv-decompresses-raw-gzip", () =>
    {
        using var input = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes("<tv><programme channel='c' start='20261016100000 +0000' stop='20261016110000 +0000'><title>Compressed</title></programme></tv>"));
        input.Position = 0;
        Equal("Compressed", CatalogImporter.ParseXmlTvAsync(input, new HashSet<string> { "c" }, default).GetAwaiter().GetResult().Single().Title);
    }),
    ("import-errors-are-finite-and-sanitized", () =>
    {
        Equal("import-failed", ImportFailure.Code(new InvalidOperationException("untrusted diagnostic")));
        Equal("metadata-too-large", ImportFailure.Code(new InvalidOperationException("metadata-too-large")));
        Equal("guide-invalid-xml", ImportFailure.Code(new System.Xml.XmlException("untrusted diagnostic")));
        Equal("source-auth-rejected", ImportFailure.Code(new HttpRequestException("untrusted diagnostic", null, HttpStatusCode.Forbidden)));
    }),
    ("proxy-origin-rejects-nonloopback-despite-spoofed-xff", () =>
    {
        var proxy = new ProxyOrigin("https://dvr.example.test");
        foreach (var peer in new[] { "192.0.2.5", "10.0.0.2", "::ffff:192.0.2.5" })
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            context.Request.Host = new Microsoft.AspNetCore.Http.HostString("dvr.example.test");
            context.Request.Scheme = "http";
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
            False(proxy.TryApply(context));
            Equal(IPAddress.Parse(peer), context.Connection.RemoteIpAddress!);
            Equal("http", context.Request.Scheme);
        }
        var missingPeer = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        missingPeer.Request.Host = new Microsoft.AspNetCore.Http.HostString("dvr.example.test");
        missingPeer.Request.Headers["X-Forwarded-Proto"] = "https";
        missingPeer.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        False(proxy.TryApply(missingPeer));
    }),
    ("proxy-origin-preserves-loopback-peer-despite-external-xff", () =>
    {
        var proxy = new ProxyOrigin("https://dvr.example.test");
        foreach (var peer in new[] { "127.0.0.1", "::1" })
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            context.Request.Host = new Microsoft.AspNetCore.Http.HostString("dvr.example.test");
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-For"] = "192.0.2.5";
            True(proxy.TryApply(context));
            Equal(IPAddress.Parse(peer), context.Connection.RemoteIpAddress!);
            Equal("https", context.Request.Scheme);
            Equal("dvr.example.test", context.Request.Host.Value!);
        }
    }),
    ("proxy-origin-trusted-marker-requires-current-validated-forwarding", () =>
    {
        var proxy = new ProxyOrigin("https://iptv.example.test");
        Microsoft.AspNetCore.Http.DefaultHttpContext Forwarded()
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Host = new Microsoft.AspNetCore.Http.HostString("iptv.example.test");
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            return context;
        }
        var valid = Forwarded();
        False(ProxyOrigin.IsTrustedPublicProxy(valid));
        True(proxy.TryApply(valid));
        True(ProxyOrigin.IsTrustedPublicProxy(valid));

        var local = Forwarded();
        local.Request.Headers.Remove("X-Forwarded-Proto");
        local.Request.Host = new Microsoft.AspNetCore.Http.HostString("localhost");
        local.Request.Scheme = "https";
        True(proxy.TryApply(local));
        False(ProxyOrigin.IsTrustedPublicProxy(local));

        var remote = Forwarded();
        remote.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.5");
        False(proxy.TryApply(remote));
        False(ProxyOrigin.IsTrustedPublicProxy(remote));
        var unconfigured = Forwarded();
        False(new ProxyOrigin(null).TryApply(unconfigured));
        False(ProxyOrigin.IsTrustedPublicProxy(unconfigured));
        var rejected = Forwarded();
        rejected.Request.Headers["X-Forwarded-Proto"] = "http";
        False(proxy.TryApply(rejected));
        False(ProxyOrigin.IsTrustedPublicProxy(rejected));

        // Reapplication must clear authority before even the earliest rejection.
        valid.Request.Headers["Forwarded"] = "proto=https";
        False(proxy.TryApply(valid));
        False(ProxyOrigin.IsTrustedPublicProxy(valid));
        valid.Request.Headers.Remove("Forwarded");
        True(proxy.TryApply(valid));
        True(ProxyOrigin.IsTrustedPublicProxy(valid));
        False(new ProxyOrigin(null).TryApply(valid));
        False(ProxyOrigin.IsTrustedPublicProxy(valid));
        True(proxy.TryApply(valid));
        valid.Request.Headers.Remove("X-Forwarded-Proto");
        valid.Request.Host = new Microsoft.AspNetCore.Http.HostString("localhost");
        True(proxy.TryApply(valid));
        False(ProxyOrigin.IsTrustedPublicProxy(valid));
    }),
    ("proxy-origin-invalid-config-fails-closed", () =>
    {
        foreach (var value in new[] { "http://dvr.example.test", "https://localhost", "https://127.0.0.1", "https://[::1]", "https://dvr.example.test:444", "https://user@dvr.example.test", "https://dvr.example.test/path", "https://dvr.example.test?x=y", "https://dvr.example.test#fragment" })
            Throws<InvalidOperationException>(() => _ = new ProxyOrigin(value));
    }),
    ("truth-complete-requires-evidence", () => Equal(RecordingOutcome.Complete, RecordingTruth.Classify(true, true, [], true))),
    ("truth-gap-is-partial", () => Equal(RecordingOutcome.Partial, RecordingTruth.Classify(true, true, [new Gap(DateTimeOffset.UtcNow, null, GapPrecision.Unknown, "drop")], true))),
    ("truth-no-media-is-failed", () => Equal(RecordingOutcome.Failed, RecordingTruth.Classify(false, true, [], true))),
    ("retention-exact-1440-hours", () =>
    {
        var finish = new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero);
        var state = new RetentionState(RecordingOutcome.Complete, finish, false, false, 0, true);
        False(RetentionPolicy.IsEligible(state, finish + RetentionPolicy.Age - TimeSpan.FromTicks(1)));
        True(RetentionPolicy.IsEligible(state, finish + RetentionPolicy.Age));
    }),
    ("retention-protections", () =>
    {
        var old = DateTimeOffset.UtcNow - TimeSpan.FromDays(61);
        False(RetentionPolicy.IsEligible(new(RecordingOutcome.Complete, old, true, false, 0, true), DateTimeOffset.UtcNow));
        False(RetentionPolicy.IsEligible(new(RecordingOutcome.Partial, old, false, true, 0, true), DateTimeOffset.UtcNow));
        False(RetentionPolicy.IsEligible(new(RecordingOutcome.Partial, old, false, false, 1, true), DateTimeOffset.UtcNow));
        False(RetentionPolicy.IsEligible(new(RecordingOutcome.Failed, old, false, false, 0, true), DateTimeOffset.UtcNow));
    }),
    ("one-ingest-fence", () =>
    {
        var fence = new IngestFence(); var first = fence.Acquire(Guid.NewGuid(), DateTimeOffset.UtcNow);
        Throws<InvalidOperationException>(() => fence.Acquire(Guid.NewGuid(), DateTimeOffset.UtcNow));
        Throws<InvalidOperationException>(() => fence.Release(first.Id));
        fence.MarkLocalClosed(first.Id); fence.Release(first.Id);
        Equal(2L, fence.Acquire(Guid.NewGuid(), DateTimeOffset.UtcNow).Fence);
    }),
    ("half-open-conflicts", () =>
    {
        var t = DateTimeOffset.UtcNow;
        False(SchedulePlanner.Conflicts(t, t.AddHours(1), t.AddHours(1), t.AddHours(2)));
        True(SchedulePlanner.Conflicts(t, t.AddHours(1), t.AddMinutes(59), t.AddHours(2)));
    }),
    ("padding-is-bounded-and-window-valid", () =>
    {
        SchedulePlanner.ValidatePadding(0, 0);
        SchedulePlanner.ValidatePadding(3600, 3600);
        Throws<ArgumentOutOfRangeException>(() => SchedulePlanner.ValidatePadding(-1, 0));
        Throws<ArgumentOutOfRangeException>(() => SchedulePlanner.ValidatePadding(0, 3601));
        Throws<ArgumentException>(() => SchedulePlanner.PaddedWindow(1000, 1000, 0, 0));
    }),
    ("episode-identity-validation", () =>
    {
        Equal("dd_progid:EP12345678.0001", EpisodeIdentity.Parse("dd_progid", "EP12345678.0001")!);
        Equal("xmltv_ns:0.2.4/1", EpisodeIdentity.Parse("xmltv_ns", "0.2.4/1")!);
        True(EpisodeIdentity.Parse("dd_progid", "") is null);
        True(EpisodeIdentity.Parse("xmltv_ns", "unknown") is null);
        True(EpisodeIdentity.Parse("onscreen", "S1 E2") is null);
    }),
    ("xmltv-adjacent-siblings-are-not-skipped", () =>
    {
        const string xml = "<tv><programme channel='c' start='20261016100000 -0400' stop='20261016110000 -0400'><title>First</title><category>Series</category><episode-num system='dd_progid'>EP1.1</episode-num></programme><programme channel='c' start='20261016110000 -0400' stop='20261016120000 -0400'><title>Second</title><category>Movie</category><episode-num system='onscreen'>bad</episode-num></programme></tv>";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var items = CatalogImporter.ParseXmlTv(input).ToArray();
        Equal(2, items.Length); Equal("First", items[0].Title); Equal("Second", items[1].Title);
        Equal("dd_progid:EP1.1", items[0].EpisodeKey!); True(items[1].EpisodeKey is null);
    }),
    ("xmltv-totals-and-partial-dates-are-read", () =>
    {
        static string P(string body, int hour) => $"<programme channel='c' start='20261016{hour:D2}0000 -0400' stop='20261016{hour + 1:D2}0000 -0400'><title>T{hour}</title>{body}</programme>";
        var xml = "<tv>" +
            P("<episode-num system='xmltv_ns'>1/5.2/10.0/1</episode-num><date>2019</date>", 10) +
            P("<episode-num system='xmltv_ns'>.3/8.</episode-num><date>201905</date>", 11) +
            P("<episode-num system='xmltv_ns'>0.0.</episode-num><date>20201005120000 +0000</date>", 12) +
            P("<date>201913</date>", 13) +
            P("<date>2019-05-04</date>", 14) + "</tv>";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var items = CatalogImporter.ParseXmlTv(input).ToArray();
        Equal(5, items.Length);
        Equal(2, items[0].SeasonNumber!.Value); Equal(3, items[0].EpisodeNumber!.Value); Equal("2019", items[0].OriginalAirDate!);
        True(items[1].SeasonNumber is null); Equal(4, items[1].EpisodeNumber!.Value); Equal("2019-05", items[1].OriginalAirDate!);
        Equal(1, items[2].SeasonNumber!.Value); Equal("2020-10-05", items[2].OriginalAirDate!);
        True(items[3].OriginalAirDate is null);
        Equal("2019-05-04", items[4].OriginalAirDate!);
    }),
    ("handle-bound-owned-deletion-rejects-replacement", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "iptv-dvr-delete-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "owned.bin"); File.WriteAllText(path, "first");
            var rootIdentity = OwnedFileDeletion.ReadDirectory(root); var oldIdentity = OwnedFileDeletion.ReadFile(path);
            File.Delete(path); File.WriteAllText(path, "replacement");
            Throws<InvalidOperationException>(() => OwnedFileDeletion.Delete(root, rootIdentity, "owned.bin", oldIdentity)); True(File.Exists(path));
            var currentIdentity = OwnedFileDeletion.ReadFile(path); OwnedFileDeletion.Delete(root, rootIdentity, "owned.bin", currentIdentity); False(File.Exists(path));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }),
    ("retention-admission-honors-keep-and-playback", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "iptv-dvr-retention-" + Guid.NewGuid().ToString("N")); var state=Path.Combine(root,"state");var media=Path.Combine(root,"media");Directory.CreateDirectory(media);
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",state},{"Dvr:MediaRoot",media}}).Build();using var store=new DvrStore(config);
            var file=Path.Combine(media,"Other","old.mkv");Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.WriteAllText(file,"owned");var rootId=OwnedFileDeletion.ReadDirectory(media);var fileId=OwnedFileDeletion.ReadFile(file);var old=DateTimeOffset.UtcNow.AddDays(-61).ToUnixTimeMilliseconds();
            store.Db.Execute("UPDATE settings SET retention_enabled=1,root_volume=?,root_file_id=? WHERE id=1",rootId.Volume,rootId.FileId);
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,keep_flag,has_media,published_path,published_volume,published_file_id) VALUES('r','j','old','complete',?,1,1,'Other/old.mkv',?,?)",old,fileId.Volume,fileId.FileId);
            var retention=new RetentionService(store,NullLogger<RetentionService>.Instance);retention.Sweep(DateTimeOffset.UtcNow);True(File.Exists(file));
            store.Db.Execute("UPDATE recordings SET keep_flag=0 WHERE id='r'");store.Db.Execute("INSERT INTO playback_leases(id,recording_id,session_id,expires_ms) VALUES('p','r','s',?)",DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());retention.Sweep(DateTimeOffset.UtcNow);True(File.Exists(file));
            store.Db.Execute("UPDATE playback_leases SET ended_ms=? WHERE id='p'",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());retention.Sweep(DateTimeOffset.UtcNow);False(File.Exists(file));Equal("deleted",store.Db.Scalar<string>("SELECT deletion_state FROM recordings WHERE id='r'")!);
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }),
    ("owned-deletion-rejects-nested-link-traversal", () =>
    {
        var basePath=Path.Combine(Path.GetTempPath(),"iptv-dvr-link-"+Guid.NewGuid().ToString("N"));var root=Path.Combine(basePath,"root");var outside=Path.Combine(basePath,"outside");Directory.CreateDirectory(root);Directory.CreateDirectory(outside);var link=Path.Combine(root,"nested");
        try
        {
            Directory.CreateSymbolicLink(link,outside);var sentinel=Path.Combine(outside,"sentinel.bin");File.WriteAllText(sentinel,"outside");var rootId=OwnedFileDeletion.ReadDirectory(root);var fileId=OwnedFileDeletion.ReadFile(sentinel);
            Throws<InvalidOperationException>(()=>OwnedFileDeletion.Delete(root,rootId,"nested/sentinel.bin",fileId));True(File.Exists(sentinel));
        }
        finally { if(Directory.Exists(link))Directory.Delete(link);if(Directory.Exists(root))Directory.Delete(root);if(Directory.Exists(outside))Directory.Delete(outside,true);if(Directory.Exists(basePath))Directory.Delete(basePath); }
    }),
    ("series-rules-materialize-future-unique-episodes", () =>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-series-"+Guid.NewGuid().ToString("N"));
        try
        {
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",Path.Combine(root,"media")}}).Build();using var store=new DvrStore(config);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','s',1)");store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('c','s','c','Channel','secret',1)");
            store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,episode_key,identity,category) VALUES('p1','c','Series',?,?, 'dd_progid:EP.1','verified','tv')",now+60000,now+120000);
            var scheduler=new SchedulingService(store);var first=scheduler.UpsertSeries("p1",0,0,now);var same=scheduler.UpsertSeries("p1",0,0,now);Equal(first.RuleId,same.RuleId);Equal(1L,store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs"));
            store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,episode_key,identity,category) VALUES('p2','c','Series',?,?, 'dd_progid:EP.2','verified','tv')",now+180000,now+240000);
            store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,episode_key,identity,category) VALUES('p3','c','Series',?,?, 'dd_progid:EP.1','verified','tv')",now+300000,now+360000);
            store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,episode_key,identity,category) VALUES('p4','c','Series',?,?, 'dd_progid:EP.3','verified','tv')",now+200000,now+260000);
            Equal(1,scheduler.MaterializeAll(now));Equal(3L,store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs"));Equal(1L,store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE state='conflict' AND reason='one-ingest-conflict'"));Equal(1L,store.Db.Scalar<long>("SELECT COUNT(*) FROM series_episode_claims WHERE episode_key='dd_progid:EP.1'"));
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }),
    ("record-once-is-adopted-by-series", () =>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-adopt-"+Guid.NewGuid().ToString("N"));
        try{var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",Path.Combine(root,"media")}}).Build();using var store=new DvrStore(config);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','s',1)");store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('c','s','c','C','secret',1)");store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,episode_key,identity,category) VALUES('p','c','Show',?,?,'dd_progid:EP.1','verified','tv')",now+60000,now+120000);var scheduler=new SchedulingService(store);var once=scheduler.ScheduleOnce("p",0,0,now);var series=scheduler.UpsertSeries("p",0,0,now);Equal(1L,store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs"));Equal(once.JobId,store.Db.Scalar<string>("SELECT job_id FROM series_episode_claims WHERE rule_id=?",series.RuleId)!);}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }),
    ("state-root-has-exclusive-host-file-lock", () =>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-lock-"+Guid.NewGuid().ToString("N"));var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",Path.Combine(root,"media")}}).Build();
        try{using var store=new DvrStore(config);Throws<IOException>(()=>{using var duplicate=new FileStream(Path.Combine(store.StateRoot,".host.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);});}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }),
    ("segment-only-partial-retention-resumes-pending", () =>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-segment-retention-"+Guid.NewGuid().ToString("N"));var state=Path.Combine(root,"state");var media=Path.Combine(root,"media");Directory.CreateDirectory(media);
        try{var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",state},{"Dvr:MediaRoot",media}}).Build();using var store=new DvrStore(config);var segment=Path.Combine(media,".working","r","epoch-000001","segment.ts");Directory.CreateDirectory(Path.GetDirectoryName(segment)!);File.WriteAllText(segment,"owned-segment");var rootId=OwnedFileDeletion.ReadDirectory(media);var fileId=OwnedFileDeletion.ReadFile(segment);var old=DateTimeOffset.UtcNow.AddDays(-61).ToUnixTimeMilliseconds();store.Db.Execute("UPDATE settings SET retention_enabled=1,root_volume=?,root_file_id=? WHERE id=1",rootId.Volume,rootId.FileId);store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media,deletion_state) VALUES('r','j','partial','partial',?,1,'pending')",old);store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id) VALUES('seg','r',1,0,'.working/r/epoch-000001/segment.ts',4,?,13,?,?)",old,fileId.Volume,fileId.FileId);new RetentionService(store,NullLogger<RetentionService>.Instance).Sweep(DateTimeOffset.UtcNow);False(File.Exists(segment));Equal("deleted",store.Db.Scalar<string>("SELECT deletion_state FROM recordings WHERE id='r'")!);}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }),
    ("expired-bootstrap-is-recovered-locally", () =>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-bootstrap-"+Guid.NewGuid().ToString("N"));var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",Path.Combine(root,"media")}}).Build();
        try{string old;using(var first=new DvrStore(config)){old=File.ReadAllText(first.BootstrapFile);first.Db.Execute("UPDATE setup_state SET expires_ms=0 WHERE id=1");File.Delete(first.BootstrapFile);}using(var second=new DvrStore(config)){True(second.SetupRequired);True(File.Exists(second.BootstrapFile));False(File.ReadAllText(second.BootstrapFile)==old);}}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }),
    ("authentication-failures-are-bounded", () =>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-auth-"+Guid.NewGuid().ToString("N"));var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",Path.Combine(root,"media")}}).Build();
        try{using var store=new DvrStore(config);var throttle=new AuthThrottle(store);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();for(var i=0;i<5;i++)throttle.Failure("login:test",now);True(throttle.IsBlocked("login:test",now));throttle.Success("login:test");False(throttle.IsBlocked("login:test",now));}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }),
    ("xmltv-offset-normalized", () => Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), XmlTvTime.ParseUtc("20261101013000 -0400"))),
    ("url-policy", () =>
    {
        Equal("https", InputPolicy.ParseSourceUrl("https://example.invalid/list?token=synthetic").Scheme);
        Throws<ArgumentException>(() => InputPolicy.ParseSourceUrl("file:///secret"));
        Throws<ArgumentException>(() => InputPolicy.ParseSourceUrl("http://127.0.0.1/x"));
        Equal("http", InputPolicy.ParseSourceUrl("http://127.0.0.1/x", true).Scheme);
        True(InputPolicy.IsForbiddenAddress(IPAddress.Parse("169.254.169.254")));
    }),
    ("mpegts-prefix-allows-fragment-accumulation",()=>{var prefix=new byte[376];prefix[0]=0x47;prefix[188]=0x47;True(RecorderService.LooksLikeTransportStream(prefix));False(RecorderService.LooksLikeTransportStream(prefix.AsSpan(0,188)));})
    ,("c1-stream-snapshot-pins-secret-through-import-gc",()=>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-c1-"+Guid.NewGuid().ToString("N"));var barrier=Path.Combine(root,"barrier");var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",Path.Combine(root,"media")}}).Build();Environment.SetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK","true");Environment.SetEnvironmentVariable("DVR_TEST_FAKE_SECRET_STORE","true");
        try{using var store=new DvrStore(config);var oldRef=store.Secrets.Put("old-stream","http://127.0.0.1/old");store.Db.Execute("INSERT INTO sources(id,name,enabled)VALUES('s','s',1)");store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled)VALUES('c','s','c','C',?,1)",oldRef);Environment.SetEnvironmentVariable("DVR_TEST_SOURCE_SNAPSHOT_BARRIER",barrier);var snapshot=store.SnapshotChannelStreamAsync("c",CancellationToken.None);SpinWait.SpinUntil(()=>File.Exists(Path.Combine(barrier,"entered")),5000);True(File.Exists(Path.Combine(barrier,"entered")));var replace=Task.Run(async()=>{using var held=await store.LockSourceAsync("s",CancellationToken.None);var next=store.Secrets.Put("new-stream","http://127.0.0.1/new");store.Db.Execute("UPDATE channels SET stream_ref=? WHERE id='c'",next);store.DeleteSecretIfUnreferenced(oldRef);});Thread.Sleep(150);False(replace.IsCompleted);File.WriteAllText(Path.Combine(barrier,"release"),"");Equal("http://127.0.0.1/old",snapshot.GetAwaiter().GetResult());replace.GetAwaiter().GetResult();Equal("http://127.0.0.1/new",store.Secrets.Get("new-stream"));Throws<FileNotFoundException>(()=>store.Secrets.Get(oldRef));}
        finally{Environment.SetEnvironmentVariable("DVR_TEST_SOURCE_SNAPSHOT_BARRIER",null);Environment.SetEnvironmentVariable("DVR_TEST_FAKE_SECRET_STORE",null);Environment.SetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK",null);if(Directory.Exists(root))Directory.Delete(root,true);}
    })
    ,("c2-uncertain-worker-without-pid-survives-restart-and-blocks-retention",()=>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-c2-"+Guid.NewGuid().ToString("N"));var state=Path.Combine(root,"state");var media=Path.Combine(root,"media");Directory.CreateDirectory(media);var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",state},{"Dvr:MediaRoot",media},{"Dvr:FfmpegPath",(ShrinkTests.Tool("ffmpeg")??"ffmpeg")},{"Dvr:FfprobePath",(ShrinkTests.Tool("ffprobe")??"ffprobe")}}).Build();
        try{using var store=new DvrStore(config);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms)VALUES('j','c','uncertain',?,?, 'recording','r',?)",now-1000,now+60000,now);store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,started_ms,finished_ms,has_media)VALUES('r','j','uncertain','partial',?,?,1)",now-1000,now-TimeSpan.FromDays(61).TotalMilliseconds);store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms,worker_state)VALUES('l','j',1,'lost',?,'uncertain')",now-1000);using var supervisor=new ProcessSupervisor();var recorder=new RecorderService(store,new StorageGate(store),supervisor,config,NullLogger<RecorderService>.Instance);recorder.StartAsync(CancellationToken.None).GetAwaiter().GetResult();Thread.Sleep(300);recorder.StopAsync(CancellationToken.None).GetAwaiter().GetResult();Equal("lost",store.Db.Scalar<string>("SELECT state FROM ingest_leases WHERE id='l'")!);Equal("blocked",store.Db.Scalar<string>("SELECT state FROM jobs WHERE id='j'")!);var file=Path.Combine(media,".working","r","seg.ts");Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.WriteAllText(file,"owned");var rootId=OwnedFileDeletion.ReadDirectory(media);var fileId=OwnedFileDeletion.ReadFile(file);store.Db.Execute("UPDATE settings SET retention_enabled=1,root_volume=?,root_file_id=? WHERE id=1",rootId.Volume,rootId.FileId);store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id)VALUES('seg','r',0,0,'.working/r/seg.ts',1,?,5,?,?)",now,fileId.Volume,fileId.FileId);new RetentionService(store,NullLogger<RetentionService>.Instance).Sweep(DateTimeOffset.UtcNow);True(File.Exists(file));}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    })
    ,("c3-registered-failed-finalization-output-expires-exactly",()=>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-c3-"+Guid.NewGuid().ToString("N"));var media=Path.Combine(root,"media");Directory.CreateDirectory(media);var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",media}}).Build();
        try{using var store=new DvrStore(config);var old=DateTimeOffset.UtcNow.AddDays(-61).ToUnixTimeMilliseconds();var path=Path.Combine(media,".working","r","finalization","output.mkv");Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,"nonempty-invalid-remux");var rootId=OwnedFileDeletion.ReadDirectory(media);var id=OwnedFileDeletion.ReadFile(path);store.Db.Execute("UPDATE settings SET retention_enabled=1,root_volume=?,root_file_id=? WHERE id=1",rootId.Volume,rootId.FileId);store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media)VALUES('r','j','failed-output','partial',?,1)",old);store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms)VALUES('r','.working/r/finalization/output.mkv','failed',?,?,?, ?,?)",id.Volume,id.FileId,new FileInfo(path).Length,old,old);new RetentionService(store,NullLogger<RetentionService>.Instance).Sweep(DateTimeOffset.UtcNow);False(File.Exists(path));Equal("deleted",store.Db.Scalar<string>("SELECT state FROM finalization_outputs WHERE recording_id='r'")!);}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    })
    ,("p1a-stale-capture-identity-cannot-close-unknown-finalizer",()=>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-p1a-"+Guid.NewGuid().ToString("N"));var media=Path.Combine(root,"media");Directory.CreateDirectory(media);var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",media},{"Dvr:FfmpegPath",(ShrinkTests.Tool("ffmpeg")??"ffmpeg")},{"Dvr:FfprobePath",(ShrinkTests.Tool("ffprobe")??"ffprobe")}}).Build();
        try{using var store=new DvrStore(config);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms)VALUES('j','c','finalizer',?,?, 'blocked','r',?)",now-60000,now-1000,now);store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,has_media)VALUES('r','j','finalizer','finalizing',1)");store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms,worker_state,child_pid,child_started_ms,child_path)VALUES('l','j',1,'lost',?,'uncertain',2147483000,1,'D:/old-capture.exe')",now-5000);using var supervisor=new ProcessSupervisor();var recorder=new RecorderService(store,new StorageGate(store),supervisor,config,NullLogger<RecorderService>.Instance);recorder.StartAsync(CancellationToken.None).GetAwaiter().GetResult();Thread.Sleep(2500);recorder.StopAsync(CancellationToken.None).GetAwaiter().GetResult();Equal("lost",store.Db.Scalar<string>("SELECT state FROM ingest_leases WHERE id='l'")!);Equal("blocked",store.Db.Scalar<string>("SELECT state FROM jobs WHERE id='j'")!);}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    })
    ,("p1a-legacy-lost-exited-partial-stays-fenced",()=>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-p1a-legacy-"+Guid.NewGuid().ToString("N"));var media=Path.Combine(root,"media");Directory.CreateDirectory(media);var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",media},{"Dvr:FfmpegPath",(ShrinkTests.Tool("ffmpeg")??"ffmpeg")},{"Dvr:FfprobePath",(ShrinkTests.Tool("ffprobe")??"ffprobe")}}).Build();
        try{using var store=new DvrStore(config);var old=DateTimeOffset.UtcNow.AddDays(-61).ToUnixTimeMilliseconds();var segment=Path.Combine(media,".working","r","epoch-000000","segment.ts");Directory.CreateDirectory(Path.GetDirectoryName(segment)!);File.WriteAllText(segment,"legacy-owned-segment");var rootId=OwnedFileDeletion.ReadDirectory(media);var segmentId=OwnedFileDeletion.ReadFile(segment);store.Db.Execute("UPDATE settings SET retention_enabled=1,root_volume=?,root_file_id=? WHERE id=1",rootId.Volume,rootId.FileId);store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms)VALUES('j','c','legacy-finalizer',?,?, 'partial','r',?)",old-60000,old-1000,old);store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,has_media)VALUES('r','j','legacy-finalizer','partial',?,1)",old);store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id)VALUES('seg','r',0,0,'.working/r/epoch-000000/segment.ts',1,?,20,?,?)",old,segmentId.Volume,segmentId.FileId);store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms,worker_state,worker_phase,worker_generation,child_pid,child_started_ms,child_path)VALUES('l','j',1,'lost',?,'exited','legacy',0,2147483000,1,'D:/old-capture.exe')",old);using var supervisor=new ProcessSupervisor();var recorder=new RecorderService(store,new StorageGate(store),supervisor,config,NullLogger<RecorderService>.Instance);recorder.StartAsync(CancellationToken.None).GetAwaiter().GetResult();Thread.Sleep(2500);recorder.StopAsync(CancellationToken.None).GetAwaiter().GetResult();Equal("lost",store.Db.Scalar<string>("SELECT state FROM ingest_leases WHERE id='l'")!);new RetentionService(store,NullLogger<RetentionService>.Instance).Sweep(DateTimeOffset.UtcNow);True(File.Exists(segment));Throws<InvalidOperationException>(()=>store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms)VALUES('new','other',2,'active',?)",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    })
    ,("p1b-published-unattached-output-remains-owned-through-expiry",()=>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-p1b-"+Guid.NewGuid().ToString("N"));var media=Path.Combine(root,"media");Directory.CreateDirectory(media);var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",media}}).Build();
        try{using var store=new DvrStore(config);var old=DateTimeOffset.UtcNow.AddDays(-61).ToUnixTimeMilliseconds();var relative="Other/legacy.mkv";var path=Path.Combine(media,"Other","legacy.mkv");Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,"published-but-unattached");var rootId=OwnedFileDeletion.ReadDirectory(media);var id=OwnedFileDeletion.ReadFile(path);store.Db.Execute("UPDATE settings SET retention_enabled=1,root_volume=?,root_file_id=? WHERE id=1",rootId.Volume,rootId.FileId);store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms)VALUES('j','c','legacy',?,?,'partial','r',?)",old-1000,old,old);store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,finished_ms,keep_flag,has_media)VALUES('r','j','legacy','partial',?,1,1)",old);store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms)VALUES('r','.working/r/finalization/output.mkv',?,'published',?,?,?, ?,?)",relative,id.Volume,id.FileId,new FileInfo(path).Length,old,old);var retention=new RetentionService(store,NullLogger<RetentionService>.Instance);retention.Sweep(DateTimeOffset.UtcNow);True(File.Exists(path));store.Db.Execute("UPDATE recordings SET keep_flag=0 WHERE id='r'");store.Db.Execute("INSERT INTO playback_leases(id,recording_id,session_id,expires_ms)VALUES('p','r','s',?)",DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());retention.Sweep(DateTimeOffset.UtcNow);Equal(409,((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)retention.Remove("r")).StatusCode!.Value);True(File.Exists(path));store.Db.Execute("UPDATE playback_leases SET ended_ms=? WHERE id='p'",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms,worker_state,worker_phase)VALUES('l','j',1,'lost',?,'uncertain','remux')",old);retention.Sweep(DateTimeOffset.UtcNow);True(File.Exists(path));store.Db.Execute("UPDATE ingest_leases SET state='released',released_ms=? WHERE id='l'",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());store.Db.Execute("UPDATE settings SET retention_enabled=0 WHERE id=1");Equal(204,((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)retention.Remove("r")).StatusCode!.Value);Equal(204,((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)retention.Remove("r")).StatusCode!.Value);False(File.Exists(path));Equal("deleted",store.Db.Scalar<string>("SELECT state FROM finalization_outputs WHERE recording_id='r'")!);Equal("deleted",store.Db.Scalar<string>("SELECT deletion_state FROM recordings WHERE id='r'")!);}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    })
    ,("p1b-existing-published-output-adopts-before-copy-capacity",()=>
    {
        var root=Path.Combine(Path.GetTempPath(),"iptv-dvr-p1b-adopt-"+Guid.NewGuid().ToString("N"));var media=Path.Combine(root,"media");Directory.CreateDirectory(media);var ffmpeg=(ShrinkTests.Tool("ffmpeg")??"ffmpeg");var ffprobe=(ShrinkTests.Tool("ffprobe")??"ffprobe");var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Dvr:StateRoot",Path.Combine(root,"state")},{"Dvr:MediaRoot",media},{"Dvr:FfmpegPath",ffmpeg},{"Dvr:FfprobePath",ffprobe}}).Build();
        try{var relative="Other/legacy-valid.mkv";var output=Path.Combine(media,"Other","legacy-valid.mkv");Directory.CreateDirectory(Path.GetDirectoryName(output)!);var generate=new System.Diagnostics.ProcessStartInfo(ffmpeg){UseShellExecute=false,CreateNoWindow=true};foreach(var arg in new[]{"-hide_banner","-loglevel","error","-f","lavfi","-i","testsrc2=size=64x64:rate=2","-t","1","-c:v","libx264","-y",output})generate.ArgumentList.Add(arg);using(var process=System.Diagnostics.Process.Start(generate)??throw new Exception("ffmpeg-start-failed")){True(process.WaitForExit(15000));Equal(0,process.ExitCode);}using var store=new DvrStore(config);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();var segment=Path.Combine(media,".working","r","epoch-000000","segment.ts");Directory.CreateDirectory(Path.GetDirectoryName(segment)!);File.WriteAllText(segment,"segment");var rootId=OwnedFileDeletion.ReadDirectory(media);var outputId=OwnedFileDeletion.ReadFile(output);var segmentId=OwnedFileDeletion.ReadFile(segment);store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=1,root_volume=?,root_file_id=? WHERE id=1",rootId.Volume,rootId.FileId);store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,recording_id,created_ms)VALUES('j','c','legacy',?,?, 'finalizing','r',?)",now-60000,now-1000,now);store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,has_media,capture_phase)VALUES('r','j','legacy','finalizing',1,'finalizing')");store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length,file_volume,file_id)VALUES('s','r',0,0,'.working/r/epoch-000000/segment.ts',1,?,7,?,?)",now,segmentId.Volume,segmentId.FileId);store.Db.Execute("INSERT INTO finalization_outputs(recording_id,staging_relative_path,final_relative_path,state,file_volume,file_id,byte_length,created_ms,updated_ms)VALUES('r','.working/r/finalization/output.mkv',?,'published',?,?,?, ?,?)",relative,outputId.Volume,outputId.FileId,new FileInfo(output).Length,now,now);using var supervisor=new ProcessSupervisor();var recorder=new RecorderService(store,new StorageGate(store),supervisor,config,NullLogger<RecorderService>.Instance);recorder.StartAsync(CancellationToken.None).GetAwaiter().GetResult();for(var wait=0;wait<100&&store.Db.Scalar<string>("SELECT status FROM recordings WHERE id='r'")!="partial";wait++)Thread.Sleep(100);recorder.StopAsync(CancellationToken.None).GetAwaiter().GetResult();Equal(relative,store.Db.Scalar<string>("SELECT published_path FROM recordings WHERE id='r'")!);Equal("partial",store.Db.Scalar<string>("SELECT status FROM recordings WHERE id='r'")!);}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    })
};

var failed = 0;
tests.AddRange(FeedIdentityTests.Cases());
tests.AddRange(CatalogPublicationTests.Cases());
tests.AddRange(FindFoldTests.Cases());
tests.AddRange(RecordingAdmissionTests.Cases());
tests.AddRange(ProviderDispatchAuthorityTests.Cases());
tests.AddRange(CaptureOwnershipTests.Cases());
tests.AddRange(CaptureStartGraceTests.Cases());
tests.AddRange(CommercialComposeTests.Cases());
tests.AddRange(CommercialLearningTests.Cases());
tests.AddRange(PreRollFeedCheckTests.Cases());
tests.AddRange(PlexNamesTests.Cases());
tests.AddRange(PlexServerTests.Cases());
tests.AddRange(BeforeUpdateTests.Cases());
tests.AddRange(FeedQualityTests.Cases());
tests.AddRange(TopStationsTests.Cases());
tests.AddRange(LiveBufferTests.Cases());
tests.AddRange(ChannelsPageTests.Cases());
tests.AddRange(ScheduleOutlookTests.Cases());
tests.AddRange(PlexEpisodeIndexTests.Cases());
tests.AddRange(SmartPaddingTests.Cases());
tests.AddRange(FeedRetestTests.Cases());
tests.AddRange(GuideGridTests.Cases());
tests.AddRange(WebAppTests.Cases());
tests.AddRange(WeeklyHealthNoteTests.Cases());
tests.AddRange(CleanupCandidatesTests.Cases());
tests.AddRange(BookingLimitsTests.Cases());
tests.AddRange(AppSettingsTests.Cases());
tests.AddRange(HistoryTests.Cases());
tests.AddRange(GuideMatchTests.Cases());
tests.AddRange(TimeBlocksTests.Cases());
tests.AddRange(GuideUpdateRecordingTests.Cases());
tests.AddRange(InterruptedRecordingTests.Cases());
tests.AddRange(StreamBoardTests.Cases());
tests.AddRange(PlexChannelsTests.Cases());
tests.AddRange(PictureWatchTests.Cases());
tests.AddRange(ProviderWatchTests.Cases());
tests.AddRange(FeedRelinkTests.Cases());
tests.AddRange(GuideMergeTests.Cases());
tests.AddRange(BackupProviderTests.Cases());
tests.AddRange(AfterRecordingTests.Cases());
tests.AddRange(FeedDamageTests.Cases());
tests.AddRange(RecordingJoinTests.Cases());
tests.AddRange(ShrinkTests.Cases());
tests.AddRange(SelfRepairTests.Cases());
tests.AddRange(SeriesStationTests.Cases());
tests.AddRange(BigGuideTests.Cases());
tests.AddRange(OwnBackupsTests.Cases());
tests.AddRange(EverythingOkTests.Cases());
tests.AddRange(DatabaseReadingTests.Cases());
tests.AddRange(ExtraTimeTests.Cases());
tests.AddRange(RecordButtonTests.Cases());
tests.AddRange(SeriesRuleTests.Cases());
tests.AddRange(RecordingTimesTests.Cases());
tests.AddRange(QuietTimeTests.Cases());
tests.AddRange(RecordedElsewhereTests.Cases());
tests.AddRange(FavouriteTests.Cases());
tests.AddRange(DailyLineTests.Cases());
tests.AddRange(PlayTestTests.Cases());
tests.AddRange(AdChaptersTests.Cases());
tests.AddRange(AdCopyTests.Cases());
tests.AddRange(DamagedDatabaseTests.Cases());
tests.AddRange(GuideKeptTests.Cases());
tests.AddRange(TidyFolderTests.Cases());
tests.AddRange(PasswordTests.Cases());
tests.AddRange(AppUpdateTests.Cases());
tests.AddRange(NothingPersonalTests.Cases());
// "--only a,b" runs the cases whose name contains a or b; "--shard 1/4" runs every fourth case,
// so several processes can share the full suite. With no arguments everything runs.
if (args.Length == 2 && args[0] == "--only")
    tests = tests.Where(t => args[1].Split(',').Any(part => t.Name.Contains(part, StringComparison.Ordinal))).ToList();
else if (args.Length == 2 && args[0] == "--shard" && args[1].Split('/') is [var shardText, var countText])
{
    int shard = int.Parse(shardText), count = int.Parse(countText);
    if (shard < 1 || shard > count) throw new ArgumentException("shard-invalid");
    tests = tests.Where((_, index) => index % count == shard - 1).ToList();
}
foreach (var (name, test) in tests)
{
    try { test(); Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL {name}: {ex}"); }
}
Console.WriteLine($"RESULT total={tests.Count} passed={tests.Count - failed} failed={failed}");
return failed == 0 ? 0 : 1;

static void True(bool value) { if (!value) throw new Exception("expected true"); }
static void False(bool value) { if (value) throw new Exception("expected false"); }
static void Equal<T>(T expected, T actual) where T : notnull { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}"); }
static void Throws<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new Exception($"expected {typeof(T).Name}"); }
