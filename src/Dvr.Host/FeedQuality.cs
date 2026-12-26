using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dvr.Host;

internal sealed record FeedPicture(int Width, int Height, string Codec, bool? Sound, bool? Moving);

// What each copy of a station really looks like, measured from its own video. The best picture is used
// first (4K, then Full HD, then HD), unless that copy has been unreliable. A name like "FHD" is only a
// hint, for copies nobody has measured yet.
internal static partial class FeedQuality
{
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS feed_quality(
          channel_id TEXT PRIMARY KEY, checked_ms INTEGER NOT NULL, width INTEGER, height INTEGER, codec TEXT,
          sound INTEGER, moving INTEGER, waited REAL, tested_ms INTEGER, outcome TEXT, code TEXT);
        """);

    // For SQL that has channels as c, this table as q and the 30-day history as h.
    internal const string Join = " LEFT JOIN feed_quality q ON q.channel_id=c.id ";
    // Half a step lower when only the name says so: a measured Full HD copy beats one merely called that.
    internal const string Tier = """
        (CASE WHEN q.height>=1800 THEN 4.0 WHEN q.height>=1000 THEN 3.0 WHEN q.height>=700 THEN 2.0 WHEN q.height>0 THEN 1.0
          ELSE CAST(dvr_quality(c.name) AS INTEGER)-0.5 END)
        """;
    // It failed its last full test, or its recordings have mostly been failing.
    internal const string Unreliable = """
        (COALESCE(h.score,0.5)<0.4 OR COALESCE(q.outcome='bad' AND q.tested_ms>CAST(strftime('%s','now') AS INTEGER)*1000-864000000,0))
        """;

    // 2 for an unreliable copy, 1 for one that dropped often in at least two recordings, otherwise 0.
    internal const string Trouble = "(CASE WHEN " + Unreliable + " THEN 2 WHEN COALESCE(h.samples,0)>=2 AND h.score<0.65 THEN 1 ELSE 0 END)";

    internal static int Hint(string name)
    {
        var best = 1;
        foreach (Match word in Words().Matches(name.Normalize(NormalizationForm.FormKC).ToUpperInvariant()))
            best = Math.Max(best, word.Value switch
            {
                "4K" or "UHD" or "2160P" or "2160" or "3840P" => 4, "FHD" or "1080P" or "1080I" or "1080" => 3, "HD" or "720P" or "720" => 2, _ => 1
            });
        return best;
    }

    internal static string? Label(long? height) => height switch { null or <= 0 => null, >= 1800 => "4K", >= 1000 => "Full HD", >= 700 => "HD", _ => "SD" };

    // A quick look only learns the picture size. A full test (outcome set) also decides whether the copy is good.
    internal static void Save(DvrStore store, string channelId, FeedPicture? picture, string? outcome = null, string? code = null, double waited = 0)
    {
        if (picture is null && outcome is null) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        store.Db.Transaction(() =>
        {
            store.Db.Execute("INSERT OR IGNORE INTO feed_quality(channel_id,checked_ms) VALUES(?,?)", channelId, now);
            if (picture is not null)
                store.Db.Execute("UPDATE feed_quality SET checked_ms=?,width=?,height=?,codec=? WHERE channel_id=?", now, picture.Width, picture.Height, picture.Codec, channelId);
            if (outcome is not null)
                store.Db.Execute("UPDATE feed_quality SET checked_ms=?,tested_ms=?,outcome=?,code=?,waited=?,sound=?,moving=? WHERE channel_id=?", now, now, outcome, code, waited,
                    picture?.Sound is { } s ? s ? 1 : 0 : null, picture?.Moving is { } m ? m ? 1 : 0 : null, channelId);
        });
    }

    // The size and format of the video in a sample; with full, also whether the picture moves and there is sound.
    internal static async Task<FeedPicture?> Measure(ReadOnlyMemory<byte> sample, IConfiguration config, ProcessSupervisor supervisor, bool full, CancellationToken ct)
    {
        if (sample.Length < 188 * 100 || config["Dvr:FfprobePath"] is not { Length: > 0 } ffprobe) return null;
        var (code, output, _) = await Tool(supervisor, ffprobe, ["-v", "error", "-protocol_whitelist", "pipe", "-probesize", "10000000", "-analyzeduration", "5000000",
            "-f", "mpegts", "-show_entries", "stream=codec_type,codec_name,width,height,channels", "-of", "json", "pipe:0"], sample[..Math.Min(sample.Length, 12 * 1024 * 1024)], 1024 * 1024, ct);
        if (code != 0) return null;
        string codec; int width, height; bool sound;
        try
        {
            using var json = JsonDocument.Parse(output);
            var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            string? Kind(JsonElement s) => s.TryGetProperty("codec_type", out var type) ? type.GetString() : null;
            int Number(JsonElement s, string key) => s.TryGetProperty(key, out var value) && value.TryGetInt32(out var n) ? n : 0;
            var video = streams.FirstOrDefault(s => Kind(s) == "video");
            if (video.ValueKind != JsonValueKind.Object) return null;
            (width, height) = (Number(video, "width"), Number(video, "height"));
            codec = video.TryGetProperty("codec_name", out var name) ? name.GetString() ?? "" : "";
            sound = streams.Any(s => Kind(s) == "audio" && Number(s, "channels") > 0);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
        if (width <= 0 || height <= 0) return null;
        if (!full || config["Dvr:FfmpegPath"] is not { Length: > 0 } ffmpeg) return new(width, height, codec, full ? sound : null, null);

        // Full pictures only, very small and grey: enough to see whether anything changes, and cheap even for 4K.
        const int frame = 64 * 36;
        var (_, pictures, _) = await Tool(supervisor, ffmpeg, ["-v", "error", "-nostdin", "-protocol_whitelist", "pipe", "-threads", "2", "-skip_frame", "nokey", "-f", "mpegts", "-i", "pipe:0",
            "-map", "0:v:0", "-vf", "scale=64:36,format=gray", "-fps_mode", "passthrough", "-f", "rawvideo", "pipe:1"], sample, 400 * frame, ct);
        bool? moving = pictures.Length < 2 * frame ? null : false;
        for (var at = frame; moving == false && at + frame <= pictures.Length; at += frame)
        {
            long change = 0;
            for (var i = 0; i < frame; i++) change += Math.Abs(pictures[at + i] - pictures[at - frame + i]);
            if (change > frame / 2) moving = true;
        }
        if (sound)
        {
            var (heard, _, notes) = await Tool(supervisor, ffmpeg, ["-hide_banner", "-nostats", "-nostdin", "-protocol_whitelist", "pipe", "-f", "mpegts", "-i", "pipe:0",
                "-map", "0:a:0", "-af", "volumedetect", "-f", "null", "-"], sample, 1024, ct);
            var loudest = Loudest().Match(notes);
            if (heard == 0 && loudest.Success && double.Parse(loudest.Groups[1].Value, CultureInfo.InvariantCulture) < -80) sound = false;
        }
        return new(width, height, codec, sound, moving);
    }

    private static async Task<(int Code, byte[] Output, string Notes)> Tool(ProcessSupervisor supervisor, string path, string[] args, ReadOnlyMemory<byte> input, int most, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(path)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = supervisor.Start(start, "feed-quality");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var output = new MemoryStream();
        var read = Task.Run(async () =>
        {
            var part = new byte[32 * 1024];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(part)) > 0) if (output.Length + count <= most) output.Write(part, 0, count);
        });
        var notes = Task.Run(async () =>
        {
            var text = new StringBuilder();
            var part = new char[4096];
            int count;
            while ((count = await process.StandardError.ReadAsync(part)) > 0) { text.Append(part, 0, count); if (text.Length > 64_000) text.Remove(0, 32_000); }
            return text.ToString();
        });
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            try { await process.StandardInput.BaseStream.WriteAsync(input, limit.Token); } catch (IOException) { /* It has read all it needs. */ }
            try { process.StandardInput.Close(); } catch (IOException) { }
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        finally
        {
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            await Task.WhenAll(read, notes);
        }
        return (process.ExitCode, output.ToArray(), await notes);
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")] private static partial Regex Words();
    [GeneratedRegex(@"max_volume: (-?[\d.]+) dB")] private static partial Regex Loudest();
}

// Reads on for a while after a feed has answered: keeps some of the video to measure, and notes how long a viewer would have waited.
internal sealed class FeedSample(double seconds, int mostBytes)
{
    private readonly MemoryStream data = new();
    private readonly FlowMeter flow = new();
    internal double Seconds => seconds;
    internal double Waited { get; private set; }
    internal bool Ended { get; private set; }
    internal ReadOnlyMemory<byte> Data => data.GetBuffer().AsMemory(0, (int)data.Length);

    internal async Task Read(Stream feed, ReadOnlyMemory<byte> first, CancellationToken ct)
    {
        Keep(first.Span);
        var clock = Stopwatch.StartNew();
        var part = new byte[64 * 1024];
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromSeconds(seconds));
        long quietSince = 0;
        try
        {
            while (true)
            {
                var count = await feed.ReadAsync(part, time.Token);
                if (count == 0) { Ended = true; break; }
                quietSince = clock.ElapsedMilliseconds;
                Keep(part.AsSpan(0, count));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (IOException) { Ended = true; }
        // Silence at the end counts too, though no later video shows it.
        var quiet = (clock.ElapsedMilliseconds - quietSince) / 1000.0;
        if (Ended) Waited += Math.Max(0, seconds - clock.Elapsed.TotalSeconds);
        else if (quiet >= 4) Waited += quiet;

        void Keep(ReadOnlySpan<byte> bytes)
        {
            Waited += flow.Observe(bytes, Environment.TickCount64);
            var room = (int)Math.Min(bytes.Length, mostBytes - data.Length);
            if (room > 0) data.Write(bytes[..room]);
        }
    }
}
