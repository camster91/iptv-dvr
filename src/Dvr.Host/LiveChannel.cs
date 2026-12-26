using System.Diagnostics;
using System.Globalization;
using Dvr.Core;

namespace Dvr.Host;

// One station being watched in Plex. However many people watch it, it uses one provider stream.
// The feed goes through ffmpeg (copied, never re-encoded) for a clean clock, into a short buffer.
// When the feed stalls or ends, it reconnects or moves to another copy of the station while viewers
// play from the buffer, and it stays open for a while after the last one leaves because Plex often retunes.
internal sealed class LiveChannel
{
    internal static readonly TimeSpan Stall = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Connect = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WorkedFor = TimeSpan.FromSeconds(20);
    // The provider takes a moment to notice a closed connection. Opening the next one sooner could count as one too many.
    private static readonly TimeSpan Handover = TimeSpan.FromMilliseconds(750);
    // Sent at once so playback starts fast; the rest follows at normal speed and what is left over is the reserve.
    internal const double HeadStart = 4;

    private readonly DvrStore store;
    private readonly IConfiguration config;
    private readonly ProcessSupervisor supervisor;
    private readonly StreamBoard.Slot slot;
    private readonly Func<string[]> feeds;
    private readonly TimeSpan warm;
    private readonly ILogger? logger;
    private readonly LiveBuffer buffer = new();
    private readonly CancellationTokenSource stop;
    private readonly object gate = new();
    private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int viewers, visits;
    private bool closing;

    internal Task Closed { get; }

    internal LiveChannel(DvrStore store, IConfiguration config, ProcessSupervisor supervisor, StreamBoard.Slot slot, Func<string[]> feeds, TimeSpan warm, ILogger? logger)
    {
        (this.store, this.config, this.supervisor, this.slot, this.feeds, this.warm, this.logger) = (store, config, supervisor, slot, feeds, warm, logger);
        stop = CancellationTokenSource.CreateLinkedTokenSource(slot.Token);
        Closed = Task.Run(Run);
    }

    // False when it is already closing; wait for Closed and open it again.
    internal bool Join()
    {
        lock (gate)
        {
            if (closing) return false;
            viewers++; visits++; slot.Idle = false;
            return true;
        }
    }

    internal void Leave()
    {
        int visit;
        lock (gate)
        {
            if (--viewers > 0 || closing) return;
            slot.Idle = true;
            visit = visits;
        }
        _ = Task.Run(async () =>
        {
            await Task.WhenAny(Task.Delay(ready.Task.IsCompletedSuccessfully && ready.Task.Result ? warm : TimeSpan.Zero), Closed);
            lock (gate)
            {
                if (viewers > 0 || visits != visit || closing) return;
                closing = true;
            }
            stop.Cancel();
        });
    }

    internal void Stop() { lock (gate) closing = true; stop.Cancel(); }

    // Whether there is video to send. False: no copy of the station works, or its stream was needed elsewhere.
    internal Task<bool> Ready(CancellationToken ct) => ready.Task.WaitAsync(ct);
    internal bool Worked => ready.Task.IsCompletedSuccessfully && ready.Task.Result;
    internal bool Bumped => slot.Bumped;

    private async Task Run()
    {
        try
        {
            if (!slot.Clear.IsCompletedSuccessfully)
            {
                await slot.Clear.WaitAsync(stop.Token);
                await Task.Delay(Handover, stop.Token);
            }
            await KeepOpen();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger?.LogWarning("Plex channel closed {Type}", ex.GetType().Name); }
        finally
        {
            lock (gate) closing = true;
            buffer.End();
            slot.Dispose();
            ready.TrySetResult(false);
        }
    }

    private async Task KeepOpen()
    {
        var order = feeds();
        int index = 0, failures = 0;
        var lastVideo = Environment.TickCount64;
        while (!stop.IsCancellationRequested)
        {
            var feed = order[index % order.Length];
            var before = buffer.Clock;
            var started = Environment.TickCount64;
            slot.Use(feed);
            var keep = false;
            try { keep = await Watch(feed); }
            catch (Exception ex) when (!stop.IsCancellationRequested && Unusable(ex))
            { logger?.LogInformation("Plex channel feed stopped ({Reason})", ex is FeedFailure f ? f.Code : ex.GetType().Name); }
            stop.Token.ThrowIfCancellationRequested();
            if (buffer.Clock > before) { lastVideo = Environment.TickCount64; failures = 0; }
            else failures++;
            if (!ready.Task.IsCompleted && failures >= order.Length || Environment.TickCount64 - lastVideo > GiveUp.TotalMilliseconds) return;
            // A feed that had been fine gets one more go. Otherwise use the next copy of the station.
            if (!keep || Environment.TickCount64 - started < WorkedFor.TotalMilliseconds)
            {
                var latest = feeds();
                index = Next(latest, order, index, feed);
                order = latest;
                if (order[index % order.Length] != feed) slot.Switched();
            }
            await Task.Delay(failures == 0 || !ready.Task.IsCompleted ? Handover : TimeSpan.FromMilliseconds(Math.Min(5000, 500 << Math.Min(failures, 4))), stop.Token);
        }
    }

    // Keep going round the list even when it was re-ordered in the meantime, so every copy gets its turn.
    private static int Next(string[] latest, string[] order, int index, string feed)
    {
        if (!latest.SequenceEqual(order)) { index = Array.IndexOf(latest, feed); if (index < 0) return 0; }
        return (index + 1) % latest.Length;
    }

    internal static bool Unusable(Exception ex) => ex is FeedFailure or HttpRequestException or IOException or InvalidOperationException
        or ArgumentException or System.Net.Sockets.SocketException or OperationCanceledException or System.ComponentModel.Win32Exception;

    // One connection to one feed, until it ends. True when the same feed is worth another go.
    private async Task<bool> Watch(string feedId)
    {
        var ct = stop.Token;
        var uri = InputPolicy.ParseSourceUrl(await store.SnapshotChannelStreamAsync(feedId, ct), ProviderFeed.Fixture);
        var source = store.Db.Scalar<string>("SELECT source_id FROM channels WHERE id=?", feedId)!;
        using var feed = await ProviderFeed.Open(config, source, uri, ct, Connect);
        await using var input = await feed.Response.Content.ReadAsStreamAsync(ct);
        var slate = new KnownProviderSlate();
        var flow = new FlowMeter();
        var bytes = new byte[64 * 1024];
        // Enough to tell video from an error page or the provider's "unavailable" card.
        var filled = 0;
        while (filled < 32 * 1024)
        {
            var count = await ProviderFeed.Read(input, bytes.AsMemory(filled), slate, ct, Stall);
            if (count == 0) break;
            filled += count;
        }
        if (!RecorderService.LooksLikeTransportStream(bytes.AsSpan(0, filled))) throw new FeedFailure("live-input-unplayable");

        using var process = supervisor.Start(Remux(buffer.NextStart), "plex-channel-remux");
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var output = Task.Run(async () =>
        {
            var part = new byte[64 * 1024];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(part)) > 0)
            {
                buffer.Append(part.AsSpan(0, count));
                if (!ready.Task.IsCompleted && buffer.Start(HeadStart) is not null) ready.TrySetResult(true);
            }
        });
        try
        {
            long sent = 0;
            var clock = buffer.Clock;
            while (filled > 0)
            {
                slot.Note(filled, flow.Observe(bytes.AsSpan(0, filled), Environment.TickCount64));
                if (flow.Poor(Environment.TickCount64)) return false;
                using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
                write.CancelAfter(TimeSpan.FromSeconds(10));
                await process.StandardInput.BaseStream.WriteAsync(bytes.AsMemory(0, filled), write.Token);
                sent += filled;
                if (output.IsCompleted || sent > 40 * 1024 * 1024 && buffer.Clock <= clock) throw new FeedFailure("live-input-unplayable");
                filled = await ProviderFeed.Read(input, bytes, slate, ct, Stall);
            }
            return true;
        }
        catch (FeedFailure failure) when (failure.Code is "live-provider-timeout" or "live-provider-unreachable") { return true; }
        finally
        {
            // Let the last pictures through before the next connection carries on from them.
            try { process.StandardInput.Close(); } catch (IOException) { }
            await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(ct.IsCancellationRequested ? 0 : 1.5)));
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            try { await Task.WhenAll(output, errors); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        }
    }

    private ProcessStartInfo Remux(double from)
    {
        var tool = new ProcessStartInfo(Path.GetFullPath(config["Dvr:FfmpegPath"] ?? throw new InvalidOperationException("ffmpeg-not-configured")))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-v", "error", "-nostdin", "-protocol_whitelist", "pipe", "-fflags", "+genpts+discardcorrupt", "-dts_delta_threshold", "0.5",
            "-probesize", "2000000", "-analyzeduration", "1500000", "-f", "mpegts", "-i", "pipe:0", "-map", "0:v:0", "-map", "0:a?", "-c", "copy",
            "-max_interleave_delta", "500000", "-muxdelay", "0", "-muxpreload", "0",
            "-output_ts_offset", from.ToString("F3", CultureInfo.InvariantCulture), "-flush_packets", "1", "-f", "mpegts", "pipe:1" }) tool.ArgumentList.Add(arg);
        return tool;
    }

    private static readonly byte[] Nothing = Filler();
    private static byte[] Filler()
    {
        var packets = new byte[7 * 188];
        Array.Fill(packets, (byte)0xFF);
        for (var i = 0; i < packets.Length; i += 188) { packets[i] = 0x47; packets[i + 1] = 0x1F; packets[i + 3] = 0x10; }
        return packets;
    }

    // Sends the channel to one viewer until they leave or the channel closes.
    internal async Task Send(Stream viewer, CancellationToken ct)
    {
        if (buffer.Start(HeadStart) is not { } start) return;
        await Write(start.Tables);
        var number = start.Number;
        double? first = null;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var (piece, behind, ended, more) = buffer.Get(number);
            if (behind)
            {
                // Too slow to keep up: carry on from the newest full picture.
                if (buffer.Start(0) is not { } again) return;
                number = again.Number; first = null; clock.Restart();
                continue;
            }
            if (piece is null)
            {
                if (ended) return;
                // Padding that players ignore, so Plex can tell the channel is still there.
                if (!await Within(more, TimeSpan.FromSeconds(1))) await Write(Nothing);
                continue;
            }
            first ??= piece.Clock;
            var early = piece.Clock - first.Value - HeadStart - clock.Elapsed.TotalSeconds;
            if (early > 0) await Task.Delay(TimeSpan.FromSeconds(Math.Min(early, 1)), ct);
            if (early > 1) continue;
            await Write(piece.Data);
            number++;
        }

        async Task<bool> Within(Task task, TimeSpan time)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var done = await Task.WhenAny(task, Task.Delay(time, wait.Token)) == task;
            wait.Cancel();
            ct.ThrowIfCancellationRequested();
            return done;
        }
        async Task Write(byte[] data)
        {
            using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
            write.CancelAfter(TimeSpan.FromSeconds(30));
            await viewer.WriteAsync(data, write.Token);
            await viewer.FlushAsync(write.Token);
        }
    }
}
