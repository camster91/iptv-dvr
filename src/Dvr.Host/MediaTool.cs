using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Dvr.Host;

internal sealed record PictureTrack(string Codec, int Width, int Height, string Pixels, double Rate, bool Interlaced, string Setup);
internal sealed record SoundTrack(string Codec, int Rate, int Channels, string Setup);
internal sealed record MediaInfo(double Duration, PictureTrack? Picture, IReadOnlyList<SoundTrack> Sound)
{
    // Pieces with the same format can be put together without touching a single picture.
    internal bool SameFormat(MediaInfo other) => Picture is { } a && other.Picture is { } b && a.Codec == b.Codec && a.Width == b.Width && a.Height == b.Height &&
        a.Pixels == b.Pixels && Math.Abs(a.Rate - b.Rate) < 0.01 && a.Setup == b.Setup && Sound.SequenceEqual(other.Sound);
}

// Runs ffmpeg and ffprobe on saved files, out of the way of anything being recorded.
internal static class MediaTool
{
    // stop is asked every second; when it says yes the tool is ended and -1 comes back.
    internal static async Task<(int Code, string Output, string Notes)> Run(ProcessSupervisor supervisor, string? tool, IEnumerable<string> args, TimeSpan timeout,
        CancellationToken ct, Func<bool>? stop = null, bool idle = false)
    {
        if (tool is not { Length: > 0 }) throw new InvalidDataException("media-tool-missing");
        var start = new ProcessStartInfo(Path.GetFullPath(tool)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = supervisor.Start(start, "media-tool");
        try { process.PriorityClass = idle ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        var output = Tail(process.StandardOutput, 4_000_000);
        var notes = Tail(process.StandardError, 16_000);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var ended = false;
        try
        {
            while (true)
            {
                var exit = process.WaitForExitAsync(limit.Token);
                if (await Task.WhenAny(exit, Task.Delay(1000, limit.Token)) == exit) { await exit; ended = true; break; }
                limit.Token.ThrowIfCancellationRequested();
                if (stop?.Invoke() == true) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        finally
        {
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(closing.Token); } catch (OperationCanceledException) { throw new ProcessOwnershipUncertainException(); }
        }
        return (ended ? process.ExitCode : -1, await output, await notes);
    }

    private static async Task<string> Tail(StreamReader reader, int most)
    {
        var text = new StringBuilder();
        var part = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(part)) > 0) { text.Append(part, 0, count); if (text.Length > most) text.Remove(0, text.Length - most); }
        return text.ToString();
    }

    internal static async Task<MediaInfo?> Probe(ProcessSupervisor supervisor, IConfiguration config, string path, CancellationToken ct)
    {
        var (code, output, _) = await Run(supervisor, config["Dvr:FfprobePath"], ["-v", "error", "-protocol_whitelist", "file,pipe", "-show_data_hash", "md5", "-show_entries",
            "format=duration:stream=codec_type,codec_name,width,height,pix_fmt,r_frame_rate,avg_frame_rate,field_order,sample_rate,channels,extradata_hash", "-of", "json", path], TimeSpan.FromSeconds(60), ct);
        if (code != 0) return null;
        try
        {
            using var json = JsonDocument.Parse(output);
            string Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.ToString() : "";
            int Number(JsonElement e, string key) => int.TryParse(Text(e, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
            double Rate(string text) => text.Split('/') is [var a, var b] && double.TryParse(a, CultureInfo.InvariantCulture, out var x) && double.TryParse(b, CultureInfo.InvariantCulture, out var y) && y > 0 ? x / y : 0;
            var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            var video = streams.Where(s => Text(s, "codec_type") == "video").Select(s => new PictureTrack(Text(s, "codec_name"), Number(s, "width"), Number(s, "height"), Text(s, "pix_fmt"),
                Rate(Text(s, "r_frame_rate")) is > 0 and <= 120 and var r ? r : Rate(Text(s, "avg_frame_rate")), Text(s, "field_order") is "tt" or "bb" or "tb" or "bt", Text(s, "extradata_hash")))
                .FirstOrDefault(v => v.Width > 1 && v.Height > 1);
            var duration = json.RootElement.TryGetProperty("format", out var format) && double.TryParse(Text(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
            return new(duration, video, streams.Where(s => Text(s, "codec_type") == "audio" && Number(s, "channels") > 0)
                .Select(s => new SoundTrack(Text(s, "codec_name"), Number(s, "sample_rate"), Number(s, "channels"), Text(s, "extradata_hash"))).ToArray());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    // How many pictures can really be decoded in a stretch of a finished file.
    internal static async Task<int> Pictures(ProcessSupervisor supervisor, IConfiguration config, string path, double from, double seconds, CancellationToken ct)
    {
        var (_, _, notes) = await Run(supervisor, config["Dvr:FfmpegPath"], ["-hide_banner", "-nostdin", "-protocol_whitelist", "file,pipe", "-threads", "2",
            "-ss", FormattableString.Invariant($"{Math.Max(0, from):0.###}"), "-i", path, "-t", FormattableString.Invariant($"{seconds:0.###}"), "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "null", "-"], TimeSpan.FromMinutes(3), ct);
        var at = notes.LastIndexOf("frame=", StringComparison.Ordinal);
        if (at < 0) return 0;
        var digits = new string(notes[(at + 6)..].TrimStart().TakeWhile(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, CultureInfo.InvariantCulture, out var count) ? count : 0;
    }

    internal static async Task<bool> Plays(ProcessSupervisor supervisor, IConfiguration config, string path, double rate, IEnumerable<double> points, CancellationToken ct)
    {
        foreach (var at in points)
            if (await Pictures(supervisor, config, path, at, 6, ct) < rate * 6 * 0.7) return false;
        return true;
    }
}
