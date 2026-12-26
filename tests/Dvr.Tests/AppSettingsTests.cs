using System.Net;
using System.Text.Json;
using Dvr.Core;
using Dvr.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

// What a new owner can choose, and what the DVR works out by itself on Windows, macOS and Linux.
internal static class AppSettingsTests
{
    private static void InFolder(Action<string> check)
    {
        var folder = Path.Combine(TestFolders.Scratch, "dvr-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try { check(folder); } finally { Directory.Delete(folder, true); }
    }

    private static ConfigurationManager Start(string state)
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:StateRoot"] = state });
        try { AppSettings.Apply(config); }
        finally
        {
            HomeTime.Use("America/Toronto"); InputPolicy.AllowHttp = InputPolicy.AllowHomeNetwork = false;
            var plain = new ConfigurationBuilder().Build(); IngestPolicy.Configure(plain); BookingLimits.Configure(plain);
        }
        return config;
    }

    private static Dictionary<string, JsonElement> Changes(object values) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(values))!;

    private static string Refused(Action action) { try { action(); } catch (FindException ex) { return ex.Code; } return "accepted"; }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("settings-saved-choices-are-used-at-the-next-start", () => InFolder(root =>
        {
            var state = Path.Combine(root, "state"); var media = Path.Combine(root, "shows");
            Start(state);
            Require(File.ReadAllText(Path.Combine(state, "config.json")).Trim() == "{}", "a new DVR should start without choices");
            AppSettings.Save(state, Path.Combine(root, "old"), Changes(new { MediaRoot = media, MaxConcurrentIngests = 3, AllowHttpProviders = true, PlexToken = "secret-token" }));
            var config = Start(state);
            Require(config["Dvr:MediaRoot"] == media && config["Dvr:MaxConcurrentIngests"] == "3" && config["Dvr:AllowHttpProviders"] == "true", "saved choices were not used");
            Require(!JsonSerializer.Serialize(AppSettings.Report(config, state)).Contains("secret-token"), "the token came back out");
            AppSettings.Save(state, media, Changes(new { MaxConcurrentIngests = "" }));
            Require(string.IsNullOrEmpty(Start(state)["Dvr:MaxConcurrentIngests"]), "clearing a choice should go back to the default");
        }));
        yield return ("settings-an-older-dvr-keeps-its-limits", () => InFolder(state =>
        {
            File.WriteAllText(Path.Combine(state, "dvr.sqlite3"), "");
            var config = Start(state);
            Require(config["Dvr:MaxConcurrentIngests"] == "4" && config["Dvr:MaxCourtShows"] == "2" && config["Dvr:AutomaticGuideRefreshEnabled"] == "false", "limits changed by updating");
        }));
        yield return ("settings-bad-values-are-refused", () => InFolder(root =>
        {
            var state = Path.Combine(root, "state"); var media = Path.Combine(root, "media"); Start(state);
            string Try(object values, bool recordings = false) => Refused(() => AppSettings.Save(state, media, Changes(values), recordings));
            Require(Try(new { Unknown = 1 }) == "setting-unknown", "unknown setting");
            Require(Try(new { MaxConcurrentIngests = 11 }) == "setting-invalid:MaxConcurrentIngests" && Try(new { MaxConcurrentIngests = "2" }) == "setting-invalid:MaxConcurrentIngests", "stream count");
            Require(Try(new { PlexTunerPort = 80 }) == "setting-invalid:PlexTunerPort", "tuner port");
            Require(Try(new { MediaRoot = "shows" }) == "setting-invalid:MediaRoot" && Try(new { MediaRoot = Path.GetPathRoot(media) }) == "setting-invalid:MediaRoot", "recording folder");
            Require(Try(new { MediaRoot = Path.Combine(root, "other") }, true) == "media-folder-in-use", "moved away from recordings");
            Require(Try(new { PlexExportRoot = Path.Combine(media, "inside") }) == "plex-folder-overlaps", "Plex folder inside the recordings");
            Require(Try(new { PlexServerUrl = "file:///x" }) == "setting-invalid:PlexServerUrl" && Try(new { PlexServerUrl = "http://me:pw@plex" }) == "setting-invalid:PlexServerUrl", "Plex address");
            Require(Try(new { TimeZone = "Nowhere/Land" }) == "setting-invalid:TimeZone" && Try(new { TimeZone = "Europe/Amsterdam" }) == "accepted", "time zone");
        }));
        yield return ("settings-a-port-another-program-uses-is-refused", () => InFolder(root =>
        {
            // After a restart the DVR could not open that port, and would not start at all.
            var state = Path.Combine(root, "state"); Start(state);
            using var other = new TinyServer(200, "text/plain", []); var taken = other.Url.Port;
            string Try(int port, int now = 0) => Refused(() => AppSettings.Save(state, Path.Combine(root, "media"), Changes(new { PlexTunerPort = port }), tunerPort: now));
            Require(Try(taken) == "port-in-use", "a port that is taken was saved");
            Require(Try(taken, taken) == "accepted", "the port the DVR has open for Plex itself was refused");
            Require(Try(0) == "accepted", "switching it off was refused");
        }));
        yield return ("settings-damaged-file-is-not-replaced", () => InFolder(state =>
        {
            File.WriteAllText(Path.Combine(state, "config.json"), "{ not json");
            var message = ""; try { Start(state); } catch (InvalidOperationException ex) { message = ex.Message; }
            Require(message.StartsWith("settings-file-damaged", StringComparison.Ordinal) && File.ReadAllText(Path.Combine(state, "config.json")) == "{ not json", "a damaged settings file was ignored or lost");
        }));
        yield return ("home-network-names-and-addresses", () =>
        {
            foreach (var near in new[] { "127.0.0.1", "10.0.0.5", "172.31.0.1", "192.168.1.9", "::1", "::ffff:192.168.1.9", "fd00::1", "fe80::1", "100.64.0.1" }) Require(HomeNetwork.Near(IPAddress.Parse(near)), near);
            foreach (var far in new[] { "8.8.8.8", "172.32.0.1", "192.169.0.1", "2606:4700::1", "100.128.0.1" }) Require(!HomeNetwork.Near(IPAddress.Parse(far)), far);
            foreach (var name in new[] { "192.168.1.9", "[fd00::1]", "nas", "nas.local", "NAS.LAN" }) Require(HomeNetwork.Name(name), name);
            foreach (var name in new[] { "evil.example", "192.168.1.9.evil.example", "local.evil.example" }) Require(!HomeNetwork.Name(name), name);
            Require(HomeNetwork.Name("dvr.example.test", new HashSet<string> { "dvr.example.test" }), "a listed name");
        });
        yield return ("home-network-only-when-allowed", () =>
        {
            static bool Trusted(ProxyOrigin origin, string host, string? forwarded = null)
            {
                var context = new DefaultHttpContext(); context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.20");
                context.Request.Scheme = "http"; context.Request.Host = new HostString(host); context.Request.Path = "/";
                if (forwarded is not null) context.Request.Headers["X-Forwarded-Host"] = forwarded;
                return origin.TryApply(context);
            }
            Require(!Trusted(new ProxyOrigin(null), "192.168.1.9:18743"), "another device got in by default");
            Require(Trusted(new ProxyOrigin(null, true), "192.168.1.9:18743"), "a device at home was refused");
            Require(!Trusted(new ProxyOrigin(null, true), "evil.example:18743"), "another website's name was accepted");
            Require(!Trusted(new ProxyOrigin(null, true), "192.168.1.9:18743", "evil.example"), "a made-up proxy header was accepted");
        });
        yield return ("provider-links-http-and-home-only-when-allowed", () =>
        {
            static string Link(string url) { try { InputPolicy.ParseSourceUrl(url); return "ok"; } catch (ArgumentException ex) { return ex.Message; } }
            Require(Link("http://tv.example/x") == "source-url-requires-https" && !InputPolicy.MayConnect(IPAddress.Parse("192.168.1.5")), "allowed without asking");
            try
            {
                InputPolicy.AllowHttp = InputPolicy.AllowHomeNetwork = true;
                Require(Link("http://tv.example/x") == "ok" && InputPolicy.MayConnect(IPAddress.Parse("192.168.1.5")) && InputPolicy.MayConnect(IPAddress.Parse("8.8.8.8")), "refused though allowed");
                Require(!InputPolicy.MayConnect(IPAddress.Parse("169.254.169.254")) && !InputPolicy.MayConnect(IPAddress.Parse("224.0.0.1")) && !InputPolicy.MayConnect(IPAddress.Any), "an address that is never a provider");
            }
            finally { InputPolicy.AllowHttp = InputPolicy.AllowHomeNetwork = false; }
        });
        yield return ("media-tools-settings", () =>
        {
            Require(MediaTools.Resolve("comskip", "off") is null && MediaTools.Find("no-such-tool-" + Guid.NewGuid().ToString("N")) is null, "found something that isn't there");
            Require(MediaTools.Resolve("comskip", "bundled")!.StartsWith(AppContext.BaseDirectory, StringComparison.Ordinal), "bundled copy");
            var path = Path.Combine(TestFolders.Scratch, "ffmpeg"); Require(MediaTools.Resolve("ffmpeg", path) == path, "a path in the settings must win");
        });
        yield return ("time-zone-has-one-kind-of-name", () =>
        {
            try { HomeTime.Use(OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York"); Require(HomeTime.Name == "America/New_York", HomeTime.Name); }
            finally { HomeTime.Use("America/Toronto"); }
        });
        yield return ("log-file-keeps-what-happened-but-not-links", () => InFolder(folder =>
        {
            using (var log = new LogFile(folder)) log.CreateLogger("Test").Log(Microsoft.Extensions.Logging.LogLevel.Warning, default, "x", new IOException("http://provider.example/user/pass"), (_, _) => "Something failed");
            var text = File.ReadAllText(Path.Combine(folder, "dvr.log"));
            Require(text.Contains("Something failed [IOException]") && !text.Contains("provider.example"), text);
        }));
    }
}
