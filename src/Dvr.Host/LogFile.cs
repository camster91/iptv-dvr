using System.Globalization;
using System.Threading.Channels;

namespace Dvr.Host;

// Without a window there is nowhere else to look when something is wrong. Keeps the last five files of 2 MB.
internal sealed class LogFile : ILoggerProvider
{
    private const long Largest = 2_000_000;
    private const int Kept = 5;
    private readonly string folder;
    private readonly Channel<string> lines = Channel.CreateBounded<string>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Task writing;

    internal LogFile(string folder) { this.folder = folder; writing = Task.Run(Write); }

    private async Task Write()
    {
        var path = Path.Combine(folder, "dvr.log");
        while (await lines.Reader.WaitToReadAsync())
        {
            // A full or missing drive must not take the DVR down with it.
            try
            {
                Directory.CreateDirectory(folder);
                if (File.Exists(path) && new FileInfo(path).Length > Largest) Rotate(path);
                await using var file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));
                while (lines.Reader.TryRead(out var line)) await file.WriteLineAsync(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { while (lines.Reader.TryRead(out _)) { } }
        }
    }

    private static void Rotate(string path)
    {
        for (var i = Kept - 1; i >= 1; i--)
        {
            var from = i == 1 ? path : $"{path}.{i - 1}";
            if (File.Exists(from)) File.Move(from, $"{path}.{i}", overwrite: true);
        }
    }

    public ILogger CreateLogger(string categoryName) => new Writer(lines.Writer, categoryName);
    public void Dispose() { lines.Writer.TryComplete(); writing.Wait(2000); }

    private sealed class Writer(ChannelWriter<string> lines, string name) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            // The kind of error is enough. Its message can hold a provider link.
            lines.TryWrite(string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {level} {name}: {format(state, error)}{(error is null ? "" : " [" + error.GetType().Name + "]")}"));
    }
}
