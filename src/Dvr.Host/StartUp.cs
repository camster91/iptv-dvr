using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Dvr.Host;

// Starting from a shortcut: opens the DVR in the browser, and says so when it can't start.
internal static class StartUp
{
    internal const string OpenArgument = "--open";
    private static volatile bool done;

    internal static void Done() => done = true;

    // Without a window, a DVR that can't start would just not be there.
    internal static void Watch(string stateRoot, bool open) => AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        if (done || e.ExceptionObject is not Exception ex) return;
        var reason = ex.Message.Split('\n')[0].Trim();
        try
        {
            TidyFolder.Note(Path.Combine(stateRoot, "logs", "start-problem.log"), $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {reason}{Environment.NewLine}");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        if (open && OperatingSystem.IsWindows()) MessageBox(0, "The DVR could not start.\n\n" + reason, "IPTV DVR", 0x10);
    };

    // The port meant for the Plex channels, when another program had it. Recording goes on without them.
    internal static int? PlexPortTaken { get; private set; }

    // A DVR that just restarted may still be letting go of the port, so give it a moment.
    internal static bool PlexPortFree(int port, bool everyAddress, int seconds = 10)
    {
        for (var until = Environment.TickCount64 + seconds * 1000L; ; Thread.Sleep(500))
        {
            try
            {
                using var listener = new System.Net.Sockets.TcpListener(everyAddress ? System.Net.IPAddress.Any : System.Net.IPAddress.Loopback, port);
                listener.Start();
                PlexPortTaken = null;
                return true;
            }
            catch (System.Net.Sockets.SocketException) { }
            if (Environment.TickCount64 >= until) { PlexPortTaken = port; return false; }
        }
    }

    internal static async Task<bool> Running(string url)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try { return (await client.GetStringAsync(url + "/api/v1/setup")).Contains("setupRequired", StringComparison.Ordinal); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return false; }
    }

    internal static void Browse(string url)
    {
        try { Process.Start(new ProcessStartInfo(url.Replace("127.0.0.1", "localhost", StringComparison.Ordinal)) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string text, string title, uint kind);
}
