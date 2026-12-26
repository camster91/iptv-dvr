using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dvr.Core;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;

namespace Dvr.Host;

// The owner's settings live in config.json in the data folder and are changed on the Settings page.
// An environment variable (Dvr__Name) or a command line argument wins over what is in there.
internal static class AppSettings
{
    internal const string FileName = "config.json";
    private static readonly object gate = new();

    internal static string DefaultStateRoot()
    {
        if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "IPTV-DVR");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS() && home.Length > 0) return Path.Combine(home, "Library", "Application Support", "IPTV-DVR");
        return Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data && Path.IsPathFullyQualified(data) ? Path.Combine(data, "iptv-dvr")
            : home.Length > 0 ? Path.Combine(home, ".local", "share", "iptv-dvr") : "/var/lib/iptv-dvr";
    }

    internal static string DefaultMediaRoot(string stateRoot)
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        // A Windows service has no videos folder of its own that anyone would find.
        if (videos.Contains("systemprofile", StringComparison.OrdinalIgnoreCase)) videos = Environment.GetFolderPath(Environment.SpecialFolder.CommonVideos);
        return Path.Combine(videos.Length > 0 ? videos : stateRoot, "DVR Recordings");
    }

    internal static string Folder(string path) => OperatingSystem.IsWindows() ? Path.GetFullPath(path) : UnixFiles.RealFolder(path);

    // Set to nothing is the same as not set.
    internal static string? FromEnvironment(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value : null;

    // Puts config.json between the app's own defaults and the environment, and fills in what nobody has chosen.
    internal static void Apply(ConfigurationManager config)
    {
        string Pick(string variable, string key, string fallback) =>
            FromEnvironment(variable) ?? (config[key] is { Length: > 0 } chosen ? chosen : fallback);
        var state = Folder(Pick("DVR_STATE_ROOT", "Dvr:StateRoot", DefaultStateRoot()));
        var saved = Read(state) ?? Begin(state);
        var sources = ((IConfigurationBuilder)config).Sources;
        var after = sources.Select((source, i) => source is JsonConfigurationSource ? i + 1 : 0).DefaultIfEmpty(0).Max();
        sources.Insert(after, new MemoryConfigurationSource { InitialData = Flatten(saved).ToArray() });

        var plex = config["Dvr:PlexExportRoot"] is { Length: > 0 } root && Path.IsPathFullyQualified(root) ? Folder(root) : config["Dvr:PlexExportRoot"];
        MediaTools.Own = Path.Combine(state, "tools");
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Dvr:StateRoot"] = state,
            ["Dvr:MediaRoot"] = Folder(Pick("DVR_MEDIA_ROOT", "Dvr:MediaRoot", DefaultMediaRoot(state))),
            ["Dvr:PlexExportRoot"] = plex,
            ["Dvr:FfmpegPath"] = MediaTools.Resolve("ffmpeg", config["Dvr:FfmpegPath"]) ?? MediaTools.Expected("ffmpeg"),
            ["Dvr:FfprobePath"] = MediaTools.Resolve("ffprobe", config["Dvr:FfprobePath"]) ?? MediaTools.Expected("ffprobe"),
            // Cutting out ads is a choice. A path to Comskip in the settings counts as having made it.
            ["Dvr:ComskipPath"] = string.IsNullOrWhiteSpace(config["Dvr:ComskipPath"]) && !config.GetValue("Dvr:RemoveCommercials", false)
                ? null : MediaTools.Resolve("comskip", config["Dvr:ComskipPath"])
        });
        MediaTools.RecorderMissing = !File.Exists(config["Dvr:FfmpegPath"]) || !File.Exists(config["Dvr:FfprobePath"]);
        HomeTime.Configure(config);
        IngestPolicy.Configure(config);
        BookingLimits.Configure(config);
        InputPolicy.AllowHttp = config.GetValue("Dvr:AllowHttpProviders", false);
        InputPolicy.AllowHomeNetwork = config.GetValue("Dvr:AllowHomeNetworkProviders", false);
    }

    private static JsonObject? Read(string state)
    {
        var path = Path.Combine(state, FileName);
        if (!File.Exists(path)) return null;
        try { return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException(); }
        catch (JsonException) { throw new InvalidOperationException($"settings-file-damaged: {path} is not valid JSON. Correct it, or rename it to start with fresh settings."); }
    }

    // A DVR from before these were settings keeps the limits it always had.
    private static JsonObject Begin(string state)
    {
        var fresh = File.Exists(Path.Combine(state, "dvr.sqlite3"))
            ? new JsonObject { ["MaxConcurrentIngests"] = 4, ["MaxCourtShows"] = 2, ["AutomaticGuideRefreshEnabled"] = false } : new JsonObject();
        Directory.CreateDirectory(state);
        AclGuard.EnsureCurrentUserOnly(state);
        Write(state, fresh);
        return fresh;
    }

    private static void Write(string state, JsonObject settings)
    {
        var path = Path.Combine(state, FileName); var fresh = path + ".new";
        File.Delete(fresh);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(fresh, options))
        using (var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true })) settings.WriteTo(writer);
        File.Move(fresh, path, overwrite: true);
    }

    private static IEnumerable<KeyValuePair<string, string?>> Flatten(JsonObject settings)
    {
        foreach (var (key, value) in settings)
            if (value is JsonValue simple) yield return new("Dvr:" + key, simple.GetValueKind() == JsonValueKind.String ? simple.GetValue<string>() : simple.ToJsonString());
    }

    // What the Settings page shows and may change. The tokens go in but never come back out.
    internal enum Kind { Folder, Text, Number, Switch, Secret, Address }
    // Live: read whenever it is needed, so a change works without a restart.
    internal sealed record Item(string Key, Kind Kind, string? Default = null, long Least = 0, long Most = 0, bool Live = false);
    internal static readonly Item[] Items =
    [
        new("MediaRoot", Kind.Folder), new("PlexExportRoot", Kind.Folder),
        new("MaxConcurrentIngests", Kind.Number, "1", 1, IngestPolicy.Most),
        new("MinutesBefore", Kind.Number, ExtraTime.DefaultBefore.ToString(CultureInfo.InvariantCulture), 0, ExtraTime.MostMinutes, Live: true),
        new("MinutesAfter", Kind.Number, ExtraTime.DefaultAfter.ToString(CultureInfo.InvariantCulture), 0, ExtraTime.MostMinutes, Live: true),
        new("AllowHttpProviders", Kind.Switch, "false"), new("AllowHomeNetworkProviders", Kind.Switch, "false"),
        new("AutomaticGuideRefreshEnabled", Kind.Switch, "true"),
        new("RemoveCommercials", Kind.Switch, "false"),
        new("PlexServerUrl", Kind.Address, "http://127.0.0.1:32400"), new("PlexToken", Kind.Secret), new("PlexSeesFolderAs", Kind.Text), new("PlexLibraryFolder", Kind.Text),
        new("PlexTunerPort", Kind.Number, "0", 0, 65535),
        new("MediaServerUrl", Kind.Address, Live: true), new("MediaServerKey", Kind.Secret, Live: true),
        new("SonarrUrl", Kind.Address), new("SonarrApiKey", Kind.Secret),
        new("TelegramBotToken", Kind.Secret, Live: true), new("TelegramChatId", Kind.Text, Live: true), new("AlertWebhook", Kind.Secret, Live: true),
        new("AllowOtherDevices", Kind.Switch, "false"), new("PublicOrigin", Kind.Text), new("TimeZone", Kind.Text), new("BackupFolder", Kind.Folder, Live: true), new("CheckForUpdates", Kind.Switch, "true", Live: true)
    ];

    internal static object Report(IConfiguration config, string state)
    {
        var saved = Read(state) ?? new JsonObject();
        return new
        {
            items = Items.ToDictionary(item => item.Key, item =>
            {
                var wanted = saved[item.Key] is JsonValue v ? v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString() : null;
                var now = config["Dvr:" + item.Key];
                return new
                {
                    value = item.Kind == Kind.Secret ? null : Forced(item.Key) ? now : wanted ?? now ?? item.Default,
                    set = !string.IsNullOrEmpty(wanted ?? now), locked = Forced(item.Key) || Gated(config, item.Key)
                };
            }),
            found = new { ffmpeg = config["Dvr:FfmpegPath"] is { Length: > 0 } a && File.Exists(a), ffprobe = config["Dvr:FfprobePath"] is { Length: > 0 } b && File.Exists(b),
                comskip = MediaTools.Find("comskip") is not null || CommercialRemovalWorker.DetectorPath(config) is not null, plexToken = PlexServer.Token(config) is not null },
            timeZone = HomeTime.Name, dataFolder = state, restartNeeded = Pending(saved)
        };
    }

    // Read when it's needed, so a change works at once.
    internal static string? Saved(string state, string key) =>
        FromEnvironment("Dvr__" + key) ?? (Read(state)?[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { Length: > 0 } text ? text : null);

    // The same, but a value from outside config.json counts too: the command line, or the app's own settings file.
    internal static string? Now(string state, IConfiguration config, string key) =>
        FromEnvironment("Dvr__" + key) ?? (Read(state)?[key] is JsonValue value ? value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString()
            : started?.ContainsKey(key) == true ? null : config["Dvr:" + key]);

    internal static int SavedNumber(string state, string key)
    {
        var item = Items.Single(i => i.Key == key);
        var text = FromEnvironment("Dvr__" + key) ?? (Read(state)?[key] as JsonValue)?.ToJsonString() ?? item.Default;
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= item.Least && number <= item.Most
            ? (int)number : int.Parse(item.Default!, CultureInfo.InvariantCulture);
    }

    private static bool Token(string key) => Items.Any(item => item.Kind == Kind.Secret && item.Key == key) || key.EndsWith("Token", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("Key", StringComparison.OrdinalIgnoreCase) || key.EndsWith("Secret", StringComparison.OrdinalIgnoreCase) || key.EndsWith("Password", StringComparison.OrdinalIgnoreCase);

    // For a copy that leaves this folder.
    internal static string WithoutTokens(string state)
    {
        var settings = Read(state) ?? new JsonObject();
        foreach (var key in settings.Select(x => x.Key).Where(Token).ToArray()) settings.Remove(key);
        return settings.ToJsonString();
    }

    // Puts copied settings back. The tokens stay as they are now, and so does the backup folder, or the copies would be out of sight.
    internal static void Restore(string state, string copied)
    {
        lock (gate)
        {
            var settings = JsonNode.Parse(copied) as JsonObject ?? throw new JsonException();
            foreach (var key in settings.Select(x => x.Key).Where(x => Token(x) || x == "BackupFolder").ToArray()) settings.Remove(key);
            foreach (var (key, value) in Read(state) ?? new JsonObject()) if (Token(key) || key == "BackupFolder") settings[key] = value?.DeepClone();
            Write(state, settings);
        }
    }

    // Behind Cloudflare Access the DVR doesn't start without the first of these, or with the second.
    internal static bool Gated(IConfiguration config, string key) => key is "PublicOrigin" or "AllowOtherDevices" && config.GetValue<bool>("Dvr:CloudflareOnly");

    private static bool Forced(string key) => FromEnvironment("Dvr__" + key) is not null ||
        key == "MediaRoot" && FromEnvironment("DVR_MEDIA_ROOT") is not null;

    private static JsonObject? started;
    internal static void Started(string state) => started = Read(state);
    private static bool Pending(JsonObject saved) => started is not null && !JsonNode.DeepEquals(NeedingRestart(started), NeedingRestart(saved));
    private static JsonObject NeedingRestart(JsonObject settings)
    {
        var copy = (JsonObject)settings.DeepClone();
        foreach (var item in Items) if (item.Live) copy.Remove(item.Key);
        return copy;
    }

    internal static void Save(string state, string mediaRoot, IReadOnlyDictionary<string, JsonElement> changes, bool hasRecordings = false, int tunerPort = 0)
    {
        lock (gate)
        {
            var settings = Read(state) ?? new JsonObject();
            foreach (var (key, value) in changes)
            {
                var item = Items.FirstOrDefault(i => i.Key == key) ?? throw new FindException(422, "setting-unknown");
                if (Forced(key)) throw new FindException(409, "setting-locked");
                if (key == "MediaRoot" && hasRecordings) throw new FindException(409, "media-folder-in-use");
                if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())) { settings.Remove(key); continue; }
                settings[key] = Checked(item, value, state, settings["MediaRoot"]?.GetValue<string>() ?? mediaRoot, tunerPort);
            }
            Write(state, settings);
        }
    }

    private static JsonNode Checked(Item item, JsonElement value, string state, string media, int tunerPort)
    {
        FindException Bad() => new(422, "setting-invalid:" + item.Key);
        switch (item.Kind)
        {
            case Kind.Switch: return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? JsonValue.Create(value.GetBoolean()) : throw Bad();
            case Kind.Number:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) || number < item.Least || number > item.Most) throw Bad();
                if (item.Key == "PlexTunerPort" && number is > 0 and < 1024) throw Bad();
                // The DVR opens this port when it starts, and doesn't start without it. Its own port is in this list too.
                if (item.Key == "PlexTunerPort" && number != 0 && number != tunerPort && IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => x.Port == number))
                    throw new FindException(422, "port-in-use");
                return JsonValue.Create(number);
        }
        if (value.ValueKind != JsonValueKind.String || value.GetString()!.Trim() is not { Length: <= 1000 } text || text.Any(char.IsControl)) throw Bad();
        if (item.Kind == Kind.Address)
            return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 ? JsonValue.Create(text) : throw Bad();
        if (item.Key == "PublicOrigin")
        {
            // The DVR doesn't start with an address it can't use, so it is tried here first.
            var address = (text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text).TrimEnd('/').ToLowerInvariant();
            try { _ = new ProxyOrigin(address); return JsonValue.Create(address); } catch (InvalidOperationException) { throw Bad(); }
        }
        if (item.Key == "TimeZone") return TimeZoneInfo.TryFindSystemTimeZoneById(text, out _) ? JsonValue.Create(text) : throw Bad();
        if (item.Key == "TelegramBotToken" && !Alerts.BotToken().IsMatch(text) || item.Key == "TelegramChatId" && !Alerts.ChatId().IsMatch(text) || item.Key == "AlertWebhook" && Alerts.Web(text) is null) throw Bad();
        if (item.Kind != Kind.Folder) return JsonValue.Create(text);
        if (!Path.IsPathFullyQualified(text)) throw Bad();
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(Folder(text));
            bool Within(string inner, string outer) => (inner + Path.DirectorySeparatorChar).StartsWith(Path.TrimEndingDirectorySeparator(outer) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (Volumes.IsRoot(folder) || Within(state, folder) || Within(folder, state) && item.Key == "PlexExportRoot") throw Bad();
            // In there it would count as recordings and fill up their room.
            if (item.Key == "BackupFolder" && Within(folder, media)) throw new FindException(422, "backup-folder-in-recordings");
            if (item.Key == "PlexExportRoot" && !folder.Equals(Path.Combine(media, "Plex"), StringComparison.OrdinalIgnoreCase) && (Within(folder, media) || Within(media, folder)))
                throw new FindException(422, "plex-folder-overlaps");
            // A folder that can't be written to would only show up as a failed recording later.
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".dvr-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, ""); File.Delete(probe);
            return JsonValue.Create(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { throw new FindException(422, "folder-not-writable"); }
    }
}

internal static class AppSettingsEndpoints
{
    internal static void MapAppSettings(this RouteGroupBuilder api)
    {
        api.MapGet("/app-settings", (DvrStore store, IConfiguration config) => ChannelToolsEndpoints.Reply(() => AppSettings.Report(config, store.StateRoot)));
        api.MapPut("/app-settings", (Dictionary<string, JsonElement> changes, DvrStore store, IConfiguration config) => ChannelToolsEndpoints.Reply(() =>
        {
            if (changes.Keys.Any(key => AppSettings.Gated(config, key))) throw new FindException(409, "setting-locked");
            var extra = ExtraTime.Seconds(store);
            AppSettings.Save(store.StateRoot, store.MediaRoot, changes,
                hasRecordings: store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM recordings WHERE has_media=1 AND deletion_state='none')") == 1,
                tunerPort: config.GetValue<int>("Dvr:PlexTunerPort"));
            ExtraTime.DefaultChanged(store, extra, ExtraTime.Seconds(store));
            return AppSettings.Report(config, store.StateRoot);
        }));
        api.MapPost("/app-settings/restart", (DvrStore store, IHostApplicationLifetime app) => ChannelToolsEndpoints.Reply(() =>
        {
            if (store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state IN ('active','draining')") > 0) throw new FindException(409, "restart-recording-now");
            SelfRepair.RestartSoon(store.StateRoot, app);
            return new { restarting = true };
        }));
    }
}
