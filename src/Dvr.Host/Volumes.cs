namespace Dvr.Host;

// Which drive a folder is on, and how much room is left. Windows knows drives by letter. Everywhere else
// every path starts at "/", so the folder itself has to be asked.
internal static class Volumes
{
    internal static long FreeBytes(string path) => new DriveInfo(Place(path)).AvailableFreeSpace;

    // Outside Windows a network folder can't be told apart reliably, so the choice is left to the owner.
    internal static bool Fixed(string path) => !OperatingSystem.IsWindows() || new DriveInfo(Place(path)).DriveType == DriveType.Fixed;

    internal static bool IsRoot(string path) => Path.TrimEndingDirectorySeparator(path).Equals(
        Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path)!), StringComparison.OrdinalIgnoreCase);

    internal static bool Same(string left, string right) => OperatingSystem.IsWindows()
        ? string.Equals(Path.GetPathRoot(left), Path.GetPathRoot(right), StringComparison.OrdinalIgnoreCase)
        : UnixFiles.Device(Place(left)) == UnixFiles.Device(Place(right));

    // The folder may not exist yet; what counts then is where it would be made.
    private static string Place(string path)
    {
        if (OperatingSystem.IsWindows()) return Path.GetPathRoot(path)!;
        var at = Path.GetFullPath(path);
        while (!Directory.Exists(at) && Path.GetDirectoryName(at) is { } parent) at = parent;
        return at;
    }
}
