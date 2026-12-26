using System.Text.RegularExpressions;

namespace Dvr.Host;

// Keeps the DVR's own notes and work folders from slowly filling the drive.
internal static partial class TidyFolder
{
    internal const long LargestNote = 1_000_000;

    // Adds to a note file. One older file is kept, so a DVR that breaks down again and again still says why.
    internal static void Note(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && new FileInfo(path).Length > LargestNote) File.Move(path, path + ".1", overwrite: true);
        File.AppendAllText(path, text);
    }

    // Windows can hold on to a file for a moment after the program using it has ended. The work itself is done by then, so
    // that never makes it count as failed: what is still there after a few tries goes at the next start.
    internal static void Remove(string folder, int tries = 10)
    {
        for (var i = 0; i < tries && Directory.Exists(folder); i++)
            try { Directory.Delete(folder, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
    }

    [GeneratedRegex(@"\A(commercial|join)-[0-9a-f]{32}\z")]
    private static partial Regex WorkFolder();

    // Cutting ads and joining pieces happen in a folder of their own, removed when the work is done. After a crash or a
    // power cut it stays behind, with gigabytes in it. Only called once this DVR owns its data folder, so none is in use.
    internal static void ClearWork(string stateRoot)
    {
        foreach (var folder in new DirectoryInfo(stateRoot).GetDirectories())
            if (WorkFolder().IsMatch(folder.Name) && folder.LinkTarget is null)
                try { folder.Delete(true); }
                // A helper program may still be letting go of it. The next start gets another chance.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
