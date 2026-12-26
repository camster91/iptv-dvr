namespace Dvr.Host;

// ffmpeg, ffprobe and Comskip: the ones that came with the app, otherwise the ones installed on this computer.
internal static class MediaTools
{
    // The data folder can hold tools too. What is in there stays when the app is updated.
    internal static string? Own { get; set; }
    internal static bool RecorderMissing { get; set; }

    internal static string? Find(string name)
    {
        var file = name + (OperatingSystem.IsWindows() ? ".exe" : "");
        var places = new[] { Own, Path.Combine(AppContext.BaseDirectory, "tools") }.OfType<string>()
            .SelectMany(tools => new[] { Path.Combine(tools, name), Path.Combine(tools, "ffmpeg"), tools }).ToList();
        places.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => p.Trim('"')).Where(Path.IsPathFullyQualified));
        // A service on a Mac or Linux often starts with a very short PATH.
        if (!OperatingSystem.IsWindows()) places.AddRange(["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]);
        return places.Select(place => Path.Combine(place, file)).FirstOrDefault(File.Exists);
    }

    // Where it belongs when it isn't there. The DVR still starts then, and says what is missing.
    internal static string Expected(string name) => Path.Combine(AppContext.BaseDirectory, "tools", name, name + (OperatingSystem.IsWindows() ? ".exe" : ""));

    // What is in the settings: a path, nothing or "auto" to look for it. "off" is only for Comskip, which is optional.
    internal static string? Resolve(string name, string? setting) => setting?.Trim() switch
    {
        null or "" or "auto" => Find(name),
        "off" => null,
        "bundled" => Expected(name),
        var path => Path.GetFullPath(path)
    };
}
