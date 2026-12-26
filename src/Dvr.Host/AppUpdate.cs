using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Dvr.Host;

internal sealed record PackageInfo(string System, string Repository);
internal sealed record PublishedVersion(string Version, string Page, string? Zip, string? Sums, long Bytes);
internal sealed record UpdateRequest(string Version);

// Looks once a day whether there is a newer version, and puts it in place when the owner asks. UpdateSwap does the part
// for which the DVR has to be off. Only a published download carries the marker this needs; a DVR someone built
// for themselves is left alone.
internal sealed class AppUpdate(DvrStore store, IConfiguration config, IHostApplicationLifetime app, ILogger<AppUpdate> logger) : BackgroundService
{
    internal const string Marker = "update.json", Contents = "files.txt", NewEnding = ".update-new", OldEnding = ".update-old", FailedEnding = ".update-failed";
    private const long MostExtra = 500L * 1024 * 1024, MostDownload = 1024L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly PackageInfo? package = Package(AppContext.BaseDirectory);
    private readonly SemaphoreSlim one = new(1, 1);
    private volatile PublishedVersion? latest;
    private long checkedMs;
    private volatile string? problem, step;
    private volatile int percent;

    // Pages of the project on GitHub. A test puts its own server here.
    private string? TestServer => ProviderFeed.Fixture ? config["Dvr:UpdateServer"] : null;
    private bool Wanted => AppSettings.Now(store.StateRoot, config, "CheckForUpdates") is not { } value || !value.Equals("false", StringComparison.OrdinalIgnoreCase);
    // A service belongs to an administrator, and the other systems have an install script or Docker for this.
    private bool OneClick => package?.System == "win-x64" && OperatingSystem.IsWindows() && !WindowsServiceHelpers.IsWindowsService() &&
        string.Equals(Environment.ProcessPath, Path.Combine(AppContext.BaseDirectory, "Dvr.Host.exe"), StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(AppContext.BaseDirectory, Contents));

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (package is null) return;
        await Task.Delay(TimeSpan.FromMinutes(TestServer is null ? 3 : 0.1), ct);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
        do
        {
            try { UpdateSwap.TidyUp(store.StateRoot, AppContext.BaseDirectory, BeforeUpdate.Version); if (Wanted) await Check(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogInformation("Looking for a new version didn't work ({Type}).", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal static PackageInfo? Package(string folder)
    {
        try
        {
            return JsonSerializer.Deserialize<PackageInfo>(File.ReadAllText(Path.Combine(folder, Marker)), Json) is { System: { Length: > 0 }, Repository: { } name } found
                && name.Split('/') is { Length: 2 } parts && parts.All(x => x.Length > 0 && x.Any(char.IsAsciiLetterOrDigit) && x.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ? found : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // Test versions such as 1.2.0-beta are never offered, but someone who has one gets the finished version.
    internal static bool Newer(string candidate, string current)
    {
        var parts = current.Split('-', 2);
        return Version.TryParse(candidate, out var next) && next.Build >= 0 && Version.TryParse(parts[0], out var now) && (next > now || next == now && parts.Length == 2);
    }

    internal static PublishedVersion? Read(string answer, string system, string downloads)
    {
        using var json = JsonDocument.Parse(answer); var root = json.RootElement;
        var version = (root.GetProperty("tag_name").GetString() ?? "").TrimStart('v');
        var page = root.TryGetProperty("html_url", out var url) && url.GetString() is { } text && text.StartsWith(downloads, StringComparison.Ordinal) ? text : downloads + "releases";
        (string? Url, long Size) File(string name) => root.GetProperty("assets").EnumerateArray().Where(x => x.GetProperty("name").GetString() == name)
            .Select(x => (x.GetProperty("browser_download_url").GetString(), x.GetProperty("size").GetInt64())).FirstOrDefault(x => x.Item1!.StartsWith(downloads, StringComparison.Ordinal));
        var zip = File(ZipName(version, system));
        return Version.TryParse(version, out _) ? new(version, page, zip.Url, File("SHA256SUMS").Url, zip.Size) : null;
    }

    private static string ZipName(string version, string system) => $"iptv-dvr-{version}-{system}.zip";

    private static HttpClient Web()
    {
        // GitHub wants a name. This one is the same for everybody. Nothing about this DVR or its owner is sent.
        var client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20) }) { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("iptv-dvr");
        return client;
    }

    private async Task Check(CancellationToken ct)
    {
        if (package is null) throw new FindException(409, "update-by-hand");
        using var web = Web(); using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(40));
        using var answer = await web.GetAsync($"{TestServer ?? "https://api.github.com"}/repos/{package.Repository}/releases/latest", limit.Token);
        // Nothing has been published yet.
        latest = answer.StatusCode == HttpStatusCode.NotFound ? null
            : Read(await answer.EnsureSuccessStatusCode().Content.ReadAsStringAsync(limit.Token), package.System, $"{TestServer ?? "https://github.com"}/{package.Repository}/");
        Interlocked.Exchange(ref checkedMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    internal static string? Busy(DvrStore store, long now) =>
        store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM ingest_leases WHERE state IN ('active','draining')) OR EXISTS(SELECT 1 FROM jobs WHERE state IN ('recording','finalizing') AND end_ms>?)", now - 6 * 3_600_000L) == 1 ? "update-recording-now"
        // Ten minutes is enough for an ordinary update, and for one that has to be undone.
        : store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM jobs WHERE state='scheduled' AND start_ms<? AND end_ms>?)", now + 15 * 60_000L, now) == 1 ? "update-recording-soon" : null;

    internal static void Verify(string file, string name, string sums)
    {
        var wanted = sums.Split('\n').Select(line => line.Trim().Split(' ', 2)).Where(x => x.Length == 2 && x[1].TrimStart(' ', '*') == name).Select(x => x[0]).FirstOrDefault();
        using var stream = File.OpenRead(file);
        if (wanted is null || !Convert.ToHexString(SHA256.HashData(stream)).Equals(wanted, StringComparison.OrdinalIgnoreCase)) throw new FindException(409, "update-damaged");
    }

    // Lays the new app out in its own folder and checks that it is whole.
    internal static void Unpack(string zip, string to, string system)
    {
        var loose = to + "-files";
        if (Directory.Exists(loose)) Directory.Delete(loose, true);
        try
        {
            ZipFile.ExtractToDirectory(zip, loose);
            var made = Path.Combine(loose, "iptv-dvr");
            if (Package(made)?.System != system || !File.Exists(Path.Combine(made, Contents)) || new[] { "Dvr.Host.exe", "Dvr.Host.dll", "wwwroot/index.html", "tools/ffmpeg/ffmpeg.exe" }.Concat(List(made)).Any(x => !File.Exists(Path.Combine(made, x))))
                throw new FindException(409, "update-damaged");
            Directory.Move(made, to);
        }
        catch (InvalidDataException) { throw new FindException(409, "update-damaged"); }
        finally { if (Directory.Exists(loose)) Directory.Delete(loose, true); }
    }

    private static string[] List(string folder) => File.ReadAllLines(Path.Combine(folder, Contents)).Where(x => x.Length > 0).ToArray();

    // What someone, or the installer, put in the app's folder. It isn't ours to lose.
    internal static string[] Extra(string folder)
    {
        var ours = List(folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(folder, x).Replace('\\', '/')).Where(x => !ours.Contains(x)).ToArray();
    }

    internal static void CarryOver(string from, string to)
    {
        var extra = Extra(from);
        if (extra.Sum(x => new FileInfo(Path.Combine(from, x)).Length) > MostExtra) throw new FindException(409, "update-folder-shared");
        foreach (var file in extra.Where(x => !File.Exists(Path.Combine(to, x))))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(to, file))!);
            File.Copy(Path.Combine(from, file), Path.Combine(to, file));
        }
    }

    // The whole app folder is moved aside. A database or recordings in there would go with it, and an undo would bring back old ones.
    internal static bool HoldsData(string home, string?[] folders)
    {
        static string End(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return folders.Any(x => !string.IsNullOrWhiteSpace(x) && End(x).StartsWith(End(home), StringComparison.OrdinalIgnoreCase));
    }

    // The helper is a copy of the app as it is now: it has to work even if the new version doesn't, and can't sit in a folder it moves.
    internal static void MakeHelper(string home, string helper)
    {
        foreach (var file in List(home).Where(x => File.Exists(Path.Combine(home, x)) && !x.StartsWith("tools/", StringComparison.Ordinal) && !x.StartsWith("wwwroot/", StringComparison.Ordinal)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(helper, file))!);
            File.Copy(Path.Combine(home, file), Path.Combine(helper, file));
        }
    }

    private void Begin(string version)
    {
        if (!OneClick) throw new FindException(409, "update-by-hand");
        if (latest is not { Zip: not null, Sums: not null } wanted || wanted.Version != version || !Newer(version, BeforeUpdate.Version)) throw new FindException(409, "update-not-found");
        if (HoldsData(AppContext.BaseDirectory, [store.StateRoot, store.MediaRoot, config["Dvr:PlexExportRoot"], config["Dvr:CaptureSpoolRoot"], config["Dvr:SegmentArchiveRoot"], OwnBackups.Folder(store)])) throw new FindException(409, "update-folder-shared");
        if (Busy(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is { } busy) throw new FindException(409, busy);
        if (!one.Wait(0)) throw new FindException(409, "update-running");
        (problem, percent, step) = (null, 0, "download");
        _ = Task.Run(async () =>
        {
            try { await Install(wanted, app.ApplicationStopping); }
            catch (Exception ex)
            {
                problem = ex is FindException known ? known.Code : ex is HttpRequestException or OperationCanceledException ? "update-download-failed" : ex is IOException or UnauthorizedAccessException ? "update-folder-not-writable" : "update-failed";
                logger.LogWarning("The new version wasn't installed ({Code}, {Type}).", problem, ex.GetType().Name);
                step = null; one.Release();
            }
        });
    }

    private async Task Install(PublishedVersion wanted, CancellationToken ct)
    {
        string home = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), fresh = home + NewEnding, folder = UpdateSwap.Folder(store.StateRoot), zip = Path.Combine(folder, "download.zip"), helper = Path.Combine(folder, "helper");
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
            Directory.CreateDirectory(folder);
            var database = new FileInfo(Path.Combine(store.StateRoot, "dvr.sqlite3")).Length;
            if (wanted.Bytes > MostDownload || Volumes.FreeBytes(folder) < wanted.Bytes * 3 + database * 3 + 500_000_000 || Volumes.FreeBytes(Path.GetDirectoryName(home)!) < wanted.Bytes * 5 + 500_000_000) throw new FindException(409, "update-no-room");
            using (var web = Web())
            {
                var sums = await web.GetStringAsync(wanted.Sums, ct);
                using var answer = (await web.GetAsync(wanted.Zip, HttpCompletionOption.ResponseHeadersRead, ct)).EnsureSuccessStatusCode();
                await using var from = await answer.Content.ReadAsStreamAsync(ct);
                await using (var file = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var part = new byte[256 * 1024]; long got = 0;
                    for (int n; (n = await from.ReadAsync(part, ct)) > 0;)
                    {
                        if ((got += n) > wanted.Bytes) throw new FindException(409, "update-damaged");
                        await file.WriteAsync(part.AsMemory(0, n), ct);
                        percent = (int)(got * 100 / Math.Max(1, wanted.Bytes));
                    }
                }
                Verify(zip, ZipName(wanted.Version, package!.System), sums);
            }
            step = "unpack";
            Unpack(zip, fresh, package.System);
            File.Delete(zip);
            if ((FileVersionInfo.GetVersionInfo(Path.Combine(fresh, "Dvr.Host.dll")).ProductVersion ?? "").Split('+')[0] != wanted.Version) throw new FindException(409, "update-damaged");
            CarryOver(home, fresh);
            MakeHelper(home, helper);
            // The download took a while.
            if (Busy(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is { } busy) throw new FindException(409, busy);
            var listen = new Uri(config["Dvr:ListenUrl"] ?? "http://127.0.0.1:18743");
            UpdateSwap.Begin(new(home, fresh, store.StateRoot, Environment.ProcessId, Environment.GetCommandLineArgs()[1..].Where(x => x != StartUp.OpenArgument).ToArray(),
                $"http://127.0.0.1:{listen.Port}", BeforeUpdate.Version, wanted.Version), Path.Combine(helper, "Dvr.Host.exe"));
            step = "restart";
            logger.LogInformation("Version {Version} is being installed. The DVR stops for a moment.", wanted.Version);
            await Task.Delay(1500, CancellationToken.None); // Long enough for the page to see that.
            app.StopApplication();
        }
        catch
        {
            try { if (Directory.Exists(fresh)) Directory.Delete(fresh, true); if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal object Report() => new
    {
        version = BeforeUpdate.Version, system = package?.System, oneClick = OneClick, checks = Wanted, checkedMs = Interlocked.Read(ref checkedMs) is > 0 and var at ? at : (long?)null,
        latest = latest is { } found && Newer(found.Version, BeforeUpdate.Version) ? new { version = found.Version, page = found.Page, ready = found.Zip is not null && found.Sums is not null } : null,
        step, percent, problem, result = UpdateSwap.Result(store.StateRoot)
    };

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/app-update", (AppUpdate update) => update.Report());
        api.MapPost("/app-update/check", (AppUpdate update, CancellationToken ct) => ChannelToolsEndpoints.ReplyAsync(async () =>
        {
            try { await update.Check(ct); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { throw new FindException(409, "update-check-failed"); }
            return update.Report();
        }));
        api.MapPost("/app-update/install", (UpdateRequest request, AppUpdate update) => ChannelToolsEndpoints.Reply(() => { update.Begin(request.Version); return update.Report(); }));
    }
}
