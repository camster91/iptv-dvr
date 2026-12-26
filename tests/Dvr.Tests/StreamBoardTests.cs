using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class StreamBoardTests
{
    internal static void Limit(int limit, Action action)
    {
        static void Set(int? value) => IngestPolicy.Configure(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:MaxConcurrentIngests"] = value?.ToString() }).Build());
        Set(limit);
        try { action(); } finally { Set(1); }
    }

    // One transport packet carrying a clock value, in seconds.
    internal static void OwnDelays()
    {
        // The feed is fine; this PC stood still for 20 seconds and then caught up.
        var meter = new FlowMeter();
        long now = 1_000_000; double waited = 0;
        for (var i = 0; i < 100; i++, now += 100) waited += meter.Observe(Clock(i / 10.0), now);
        now += 20_000; meter.Blocked(20_000);
        for (var i = 100; i < 300; i++) waited += meter.Observe(Clock(i / 10.0), now);
        for (var i = 300; i < 600; i++, now += 100) waited += meter.Observe(Clock(i / 10.0), now);
        R43Fixture.Require(waited < 1 && !meter.Poor(now), "blamed the feed for " + waited + " s");
        // Ordinary work between reads never hides a feed that is too slow.
        meter = new FlowMeter(); now = 1_000_000;
        for (var i = 0; i < 600; i++, now += 100) { meter.Observe(Clock(i / 20.0), now); meter.Blocked(60); }
        R43Fixture.Require(meter.Poor(now), "slow feed missed");
    }

    internal static byte[] Clock(double seconds, int pid = 256)
    {
        var packet = new byte[188];
        var ticks = (long)(seconds * 90000);
        packet[0] = 0x47; packet[1] = (byte)(pid >> 8); packet[2] = (byte)pid; packet[3] = 0x20;
        packet[4] = 183; packet[5] = 0x10;
        packet[6] = (byte)(ticks >> 25); packet[7] = (byte)(ticks >> 17); packet[8] = (byte)(ticks >> 9);
        packet[9] = (byte)(ticks >> 1); packet[10] = (byte)((ticks & 1) << 7);
        return packet;
    }

    // Plays `seconds` of wall time, sending the clock that `media` gives for each tenth of a second.
    private static double Play(FlowMeter meter, long from, double seconds, Func<double, double?> media)
    {
        double waited = 0;
        for (var i = 0; i <= seconds * 10; i++)
            if (media(i / 10.0) is { } clock) waited += meter.Observe(Clock(clock), from + i * 100);
        return waited;
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("flow-steady-feed-never-buffers", () =>
        {
            var meter = new FlowMeter();
            var waited = Play(meter, 1000, 120, t => 5000 + t);
            Require(waited < 0.5 && !meter.Poor(121_000), "steady feed judged: " + waited);
        });
        yield return ("flow-feed-that-arrives-in-ten-second-bursts-is-fine", () =>
        {
            var meter = new FlowMeter();
            for (var burst = 0; burst < 12; burst++)
                for (var part = 0; part < 100; part++) meter.Observe(Clock(burst * 10 + part / 10.0), burst * 10_000L + (burst % 3) * 400);
            Require(!meter.Poor(120_000), "bursty feed judged as buffering");
        });
        yield return ("flow-feed-slower-than-real-time-buffers", () =>
        {
            var meter = new FlowMeter();
            var waited = Play(meter, 0, 60, t => t * 0.7);
            Require(waited is > 16 and < 20, "waited " + waited);
            Require(meter.Poor(60_000), "slow feed not judged");
        });
        yield return ("flow-repeated-stalls-buffer-even-when-the-feed-skips-ahead", () =>
        {
            var meter = new FlowMeter();
            // Six seconds of nothing in every fifteen, and what was missed never arrives.
            var waited = Play(meter, 0, 50, t => t % 15 < 9 ? t : null);
            Require(waited is > 14 and < 26, "waited " + waited);
            Require(meter.Poor(50_000), "stalling feed not judged");
        });
        yield return ("flow-one-short-stall-is-not-enough-to-switch", () =>
        {
            var meter = new FlowMeter();
            var waited = Play(meter, 0, 60, t => t is > 20 and < 27 ? null : t < 27 ? t : t - 7);
            Require(waited is > 6 and < 8, "waited " + waited);
            Require(!meter.Poor(60_000), "one stall judged as buffering");
        });
        yield return ("flow-old-trouble-is-forgotten", () =>
        {
            var meter = new FlowMeter();
            Play(meter, 0, 60, t => t * 0.7);
            Play(meter, 60_100, 90, t => 42.1 + t);
            Require(!meter.Poor(150_000), "trouble from over a minute ago still counts");
        });
        yield return ("flow-clock-reset-is-not-buffering", () =>
        {
            var meter = new FlowMeter();
            var waited = Play(meter, 0, 30, t => 90000 + t) + Play(meter, 30_100, 30, t => 12 + t) + Play(meter, 60_200, 30, t => 50000 + t);
            Require(waited < 1 && !meter.Poor(90_000), "clock reset counted: " + waited);
        });
        yield return ("flow-packets-split-across-reads-are-read-whole", () =>
        {
            var meter = new FlowMeter();
            var bytes = Enumerable.Range(0, 400).SelectMany(i => Clock(i * 0.05)).ToArray(); // half speed over 40 seconds
            double waited = 0;
            for (var at = 0; at < bytes.Length; at += 101) waited += meter.Observe(bytes.AsSpan(at, Math.Min(101, bytes.Length - at)), (long)(at / (double)bytes.Length * 40_000));
            Require(waited is > 17 and < 22, "waited " + waited);
        });
        yield return ("flow-without-a-clock-only-long-gaps-count", () =>
        {
            var meter = new FlowMeter();
            var data = TransportStream();
            double waited = 0;
            foreach (var at in new long[] { 0, 1000, 3000, 10_000, 11_000, 20_000 }) waited += meter.Observe(data, at);
            Require(waited is > 15.9 and < 16.1, "waited " + waited);
        });

        yield return ("streams-everything-counts-toward-the-same-limit", () => WithStore((store, _) => Limit(4, () =>
        {
            var board = new StreamBoard(store);
            using var a = board.TryOpen(StreamKind.Plex, "c1", "News", null, default);
            using var b = board.TryOpen(StreamKind.Plex, "c2", "Plex", null, default);
            using var c = board.TryOpen(StreamKind.Plex, "c3", "Third", null, default);
            Require(board.OpenRecording("j1", "c4", "Show") is not null, "recording refused with a stream spare");
            Require(board.Used == 4, "used " + board.Used);
            Require(board.TryOpen(StreamKind.Plex, "c5", "Fifth", null, default) is null, "a fifth stream was opened");
            c!.Dispose(); c.Dispose();
            using var d = board.TryOpen(StreamKind.Plex, "c5", "Again", null, default);
            Require(d is not null && board.Used == 4, "stream not given back once");
        })));
        yield return ("streams-recording-takes-a-stream-only-when-none-is-spare", () => WithStore((store, _) => Limit(2, () =>
        {
            var board = new StreamBoard(store);
            var bumped = 0;
            using var viewer = board.TryOpen(StreamKind.Plex, "c1", "News", () => bumped++, default)!;
            Require(board.OpenRecording("j1", "c2", "One") is not null && bumped == 0, "viewer stopped while a stream was spare");
            Require(board.OpenRecording("j2", "c3", "Two") is null && bumped == 1, "viewer kept the last stream from a recording");
            Require(viewer.Token.IsCancellationRequested, "viewer not told to stop");
            Require(board.OpenRecording("j2", "c3", "Two") is null && bumped == 1, "recording connected before the viewer let go");
            viewer.Dispose();
            Require(board.TryOpen(StreamKind.Plex, "c4", "Plex", null, default) is null, "Plex took the stream a recording was waiting for");
            Require(board.OpenRecording("j2", "c3", "Two") is not null, "recording refused after the viewer left");
            board.CloseRecording("j1"); board.CloseRecording("j1");
            Require(board.Used == 1, "used " + board.Used);
        })));
        yield return ("streams-a-check-steps-aside-for-a-viewer", () => WithStore((store, _) =>
        {
            var board = new StreamBoard(store);
            var check = board.TryCheck(1, default)!;
            using var viewer = board.TryOpen(StreamKind.Plex, "c", "Plex", null, default)!;
            Require(check.Token.IsCancellationRequested && !viewer.Clear.IsCompleted, "viewer may connect beside the check");
            check.Dispose();
            Require(viewer.Clear.IsCompleted, "viewer still waiting");
        }));
        yield return ("streams-report-names-what-is-streaming-and-past-buffering", () => WithStore((store, _) => Limit(4, () =>
        {
            SeedSource(store, "s", "P", [("f", "tsn.ca", "US| TSN HD")], [("tsn.ca", "Game", -10, 60, null)], DateTimeOffset.UtcNow);
            var board = new StreamBoard(store);
            using (board.TryCheck(4, default, channelId: "f"))
                Require(System.Text.Json.JsonSerializer.Serialize(board.Report()).Contains("\"channel\":\"TSN HD\""), "a check doesn't say which channel");
            var recording = board.OpenRecording("j", "f", "Game night")!;
            recording.Note(1_000_000, 0);
            recording.Note(1000, 3);
            recording.Note(1000, 2.5);
            var report = System.Text.Json.JsonSerializer.SerializeToElement(board.Report());
            Require(report.GetProperty("limit").GetInt32() == 4 && report.GetProperty("used").GetInt32() == 1, "counts wrong");
            var stream = report.GetProperty("streams")[0];
            Require(stream.GetProperty("kind").GetString() == "recording" && stream.GetProperty("title").GetString() == "Game night", "stream not named");
            Require(!string.IsNullOrEmpty(stream.GetProperty("channel").GetString()), "channel missing");
            var events = report.GetProperty("buffering");
            Require(events.GetArrayLength() == 1 && Math.Abs(events[0].GetProperty("seconds").GetDouble() - 5.5) < 0.1, "buffering: " + events);
            Require(!report.ToString().Contains("synthetic.invalid"), "report shows a stream address");
            board.CloseRecording("j");
            var later = System.Text.Json.JsonSerializer.SerializeToElement(new StreamBoard(store).Report());
            Require(later.GetProperty("buffering").GetArrayLength() == 1, "buffering forgotten after a restart");
        })));
    }
}
