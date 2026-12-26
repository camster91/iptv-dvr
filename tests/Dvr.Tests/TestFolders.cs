using Dvr.Host;

internal static class TestFolders
{
    // Everything the tests write goes here. On a Mac the temporary folder sits behind a link, which the DVR refuses
    // on purpose, so its real place is used.
    internal static readonly string Scratch = OperatingSystem.IsWindows() ? Path.GetTempPath() : UnixFiles.RealFolder(Path.GetTempPath());

    internal static void UseRealTemporaryFolder() { if (!OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("TMPDIR", Scratch); }

    // A small program for a test: a batch file on Windows, a shell script elsewhere.
    internal static string Script(string folder, string name, string windows, string unix)
    {
        var path = Path.Combine(folder, name + (OperatingSystem.IsWindows() ? ".cmd" : ".sh"));
        File.WriteAllText(path, OperatingSystem.IsWindows() ? windows : "#!/bin/sh\n" + unix);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
