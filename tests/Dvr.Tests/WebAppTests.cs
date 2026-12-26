using static R43Fixture;

internal static class WebAppTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Dvr.Host/wwwroot"));

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("web-app-runs-in-the-browser-only", () =>
        {
            if (!Directory.Exists(Root)) return; // UI not built in this checkout
            Require(!File.Exists(Path.Combine(Root, "manifest.webmanifest")), "still offers to install as an app");
            var index = File.ReadAllText(Path.Combine(Root, "index.html"));
            Require(!index.Contains("manifest"), "index.html links an app manifest");
            // Browsers that had the installed version fetch this once, and it removes itself.
            var worker = File.ReadAllText(Path.Combine(Root, "sw.js"));
            Require(worker.Contains("unregister") && !worker.Contains("showNotification") && !worker.Contains("respondWith"), "old background script not retired");
        });
    }
}
