using Dvr.Host;
using static R43Fixture;

internal static class PreRollFeedCheckTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        var ts = TransportStream();
        yield return ("preroll-classify-transport-stream-is-alive", () =>
            Require(PreRollFeedCheck.Classify(200, "video/mp2t", ts, false).Outcome == FeedProbeOutcome.Alive, "TS not alive"));
        yield return ("preroll-classify-404-is-dead", () =>
            Require(PreRollFeedCheck.Classify(404, null, ReadOnlySpan<byte>.Empty, false).Outcome == FeedProbeOutcome.Dead, "404 not dead"));
        yield return ("preroll-classify-500-is-dead", () =>
            Require(PreRollFeedCheck.Classify(503, null, ReadOnlySpan<byte>.Empty, false).Outcome == FeedProbeOutcome.Dead, "503 not dead"));
        yield return ("preroll-classify-connection-limit-is-not-evidence", () =>
            Require(PreRollFeedCheck.Classify(429, null, ReadOnlySpan<byte>.Empty, false).Outcome == FeedProbeOutcome.Unknown, "429 judged"));
        yield return ("preroll-classify-auth-is-not-evidence", () =>
            Require(PreRollFeedCheck.Classify(403, null, ReadOnlySpan<byte>.Empty, false).Outcome == FeedProbeOutcome.Unknown, "403 judged"));
        yield return ("preroll-classify-redirect-is-not-evidence", () =>
            Require(PreRollFeedCheck.Classify(302, null, ReadOnlySpan<byte>.Empty, false).Outcome == FeedProbeOutcome.Unknown, "302 judged"));
        yield return ("preroll-classify-empty-is-dead", () =>
            Require(PreRollFeedCheck.Classify(200, "video/mp2t", ReadOnlySpan<byte>.Empty, false).Outcome == FeedProbeOutcome.Dead, "empty alive"));
        yield return ("preroll-classify-html-is-dead", () =>
            Require(PreRollFeedCheck.Classify(200, "text/html", ts, false).Outcome == FeedProbeOutcome.Dead, "html alive"));
        yield return ("preroll-classify-garbage-is-dead", () =>
            Require(PreRollFeedCheck.Classify(200, "video/mp2t", new byte[2000], false).Outcome == FeedProbeOutcome.Dead, "garbage alive"));
        yield return ("preroll-classify-slate-is-dead", () =>
            Require(PreRollFeedCheck.Classify(200, "video/mp2t", ts, true).Code == KnownProviderSlate.Code, "slate alive"));
        yield return ("preroll-probe-live-server-alive", () =>
        {
            using var server = new TinyServer(200, "video/mp2t", ts);
            var result = PreRollFeedCheck.ProbeAsync(server.Url, true, default).GetAwaiter().GetResult();
            Require(result.Outcome == FeedProbeOutcome.Alive, "probe of live server: " + result.Code);
        });
        yield return ("preroll-probe-missing-stream-dead", () =>
        {
            using var server = new TinyServer(404, "text/plain", "gone"u8.ToArray());
            var result = PreRollFeedCheck.ProbeAsync(server.Url, true, default).GetAwaiter().GetResult();
            Require(result.Outcome == FeedProbeOutcome.Dead, "probe of 404 server: " + result.Code);
        });
        yield return ("preroll-probe-follows-the-providers-redirect", () =>
        {
            using var alive = new TinyServer(200, "video/mp2t", ts);
            using var dead = new TinyServer(404, "text/plain", "gone"u8.ToArray());
            using var toAlive = new TinyServer(302, "text/plain", [], alive.Url);
            using var toDead = new TinyServer(302, "text/plain", [], dead.Url);
            using var twice = new TinyServer(302, "text/plain", [], toAlive.Url);
            FeedProbeOutcome Probe(TinyServer server) => PreRollFeedCheck.ProbeAsync(server.Url, true, default).GetAwaiter().GetResult().Outcome;
            Require(Probe(toAlive) == FeedProbeOutcome.Alive && Probe(twice) == FeedProbeOutcome.Alive, "working feed behind a redirect not checked");
            Require(Probe(toDead) == FeedProbeOutcome.Dead, "dead feed behind a redirect not noticed");
            using var elsewhere = new TinyServer(302, "text/plain", [], new Uri("ftp://files.example/x"));
            Require(Probe(elsewhere) == FeedProbeOutcome.Unknown, "redirect that is not allowed was followed or judged");
        });
        yield return ("preroll-probe-closed-port-dead", () =>
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            var result = PreRollFeedCheck.ProbeAsync(new Uri($"http://127.0.0.1:{port}/x.ts"), true, default).GetAwaiter().GetResult();
            Require(result.Outcome == FeedProbeOutcome.Dead, "closed port: " + result.Code);
        });
        yield return ("preroll-probe-unknown-host-dead", () =>
        {
            var result = PreRollFeedCheck.ProbeAsync(new Uri("https://feed.invalid/x.ts"), false, default).GetAwaiter().GetResult();
            Require(result.Outcome == FeedProbeOutcome.Dead, "unknown host: " + result.Code);
        });
        yield return ("preroll-unreadable-feed-is-a-result-not-a-crash", () => WithStore((store, _) =>
        {
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('s','s',1)");
            store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled) VALUES('c','s','c','C','missing',1)");
            var result = PreRollFeedCheck.CheckAsync(store, "c", null, false, default).GetAwaiter().GetResult();
            Require(result == new FeedProbeResult(FeedProbeOutcome.Unknown, "source-unreadable"), "unreadable feed: " + result.Code);
        }));
        yield return ("preroll-booked-feed-is-the-last-resort-after-a-switch", () => WithStore((store, _) =>
        {
            SeedSource(store, "s", "P", [("main", "tsn.ca", "TSN"), ("backup", "tsn.ca", "TSN HD")], [("tsn.ca", "Game", 10, 60, null)], DateTimeOffset.UtcNow);
            store.Db.Execute("UPDATE channels SET enabled=1");
            var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings")!;
            store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, "main", airing));
            var id = store.Db.Scalar<string>("SELECT id FROM programmes WHERE channel_id='main'")!;
            var plan = FeedCaptureHistory.Candidates(store, airing, "main");
            Require(plan.Select(f => f.Id).SequenceEqual(new[] { "backup" }), "plan: " + string.Join(",", plan.Select(f => f.Id)));
            string? Next(params string[] tried) => store.SnapshotAlternateStreamAsync(id, "main", plan, tried.ToHashSet(), new HashSet<Uri>(), default).GetAwaiter().GetResult()?.ChannelId;
            Require(Next("main") == "backup", "backup not offered first");
            Require(Next("backup") == "main", "booked feed never tried after starting on a backup");
            Require(Next("main", "backup") is null, "feed tried twice");
        }));
        yield return ("feed-check-gives-its-stream-to-a-recording", () => WithStore((store, _) =>
        {
            var board = new StreamBoard(store);
            var slot = board.TryCheck(1, default) ?? throw new InvalidOperationException("free stream refused");
            Require(board.TryCheck(4, default) is null, "two checks at once");
            Require(board.OpenRecording("a", "c", "A") is null, "recording connected beside a running check");
            Require(slot.Token.IsCancellationRequested, "check not cancelled for the recording");
            slot.Dispose();
            Require(board.OpenRecording("a", "c", "A") is not null, "recording refused after the check ended");
            Require(board.TryCheck(1, default) is null, "check started on the recording's stream");
            using (var second = board.TryCheck(2, default)) Require(second is not null, "spare stream refused");
            board.CloseRecording("a");
            using var last = board.TryCheck(1, default); Require(last is not null, "stream not given back");
        }));
        yield return ("preroll-due-window-and-once-only", () => WithStore((store, now) =>
        {
            Job(store, "soon", "c", now + 120_000, now + 3_720_000);
            Job(store, "later", "c", now + 900_000, now + 4_500_000);
            Job(store, "imminent", "c", now + 5_000, now + 3_600_000);
            Job(store, "done", "c", now + 120_000, now + 3_720_000, state: "complete");
            var due = PreRollFeedCheck.Due(store, now).Select(r => (string)r["id"]!).ToArray();
            Require(due.SequenceEqual(new[] { "soon" }), "due set: " + string.Join(",", due));
            PreRollFeedCheck.Save(store, "soon", "c", new(FeedProbeOutcome.Dead, "source-empty"), "backup");
            Require(PreRollFeedCheck.Due(store, now).Count == 0, "checked job still due");
            Require(PreRollFeedCheck.SwitchedChannel(store, "soon") == "backup", "switch not stored");
            Require(PreRollFeedCheck.SwitchedChannel(store, "later") is null, "unchecked job has switch");
        }));
    }
}
