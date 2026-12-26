using System.Text.RegularExpressions;

namespace Dvr.Host;

// Half-made files that were set aside after a backup was put back. They only take up room, but nothing is deleted
// automatically: this lists them, and each delete needs its own approval.
internal static partial class RestoreLeftovers
{
    internal const string Ending = ".before-restore";
    private sealed record Leftover(string Id, string Recording, string Relative, long Bytes, long MadeMs);

    [GeneratedRegex(@"\A(?:output|joined)\.mkv\.([0-9a-f]{32})\.before-restore\z")]
    private static partial Regex Name();

    private static Leftover[] Find(DvrStore store)
    {
        var working = Path.Combine(store.MediaRoot, ".working");
        var found = new List<Leftover>();
        try
        {
            if (!Directory.Exists(working)) return [];
            foreach (var folder in Directory.EnumerateDirectories(working))
            {
                var recording = Path.GetFileName(folder); var place = Path.Combine(folder, "finalization");
                if (recording.Length != 32 || !recording.All(char.IsAsciiHexDigit) || !Directory.Exists(place)) continue;
                foreach (var file in new DirectoryInfo(place).EnumerateFiles("*" + Ending))
                    if (Name().Match(file.Name) is { Success: true } name && (file.Attributes & FileAttributes.ReparsePoint) == 0)
                        found.Add(new(name.Groups[1].Value, recording, $".working/{recording}/finalization/{file.Name}", file.Length, new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found.OrderBy(x => x.MadeMs).ToArray();
    }

    internal static object List(DvrStore store)
    {
        var items = Find(store).Select(x => new
        {
            id = x.Id, title = store.Db.Scalar<string>("SELECT title FROM recordings WHERE id=?", x.Recording) ?? "Recording", bytes = x.Bytes, madeMs = x.MadeMs
        }).ToArray();
        return new { items, totalBytes = items.Sum(x => x.bytes) };
    }

    internal static object Remove(DvrStore store, string id)
    {
        if (Find(store).SingleOrDefault(x => x.Id == id) is not { } leftover) throw new FindException(404, "leftover-not-found");
        try
        {
            OwnedFileDeletion.Delete(store.MediaRoot, OwnedFileDeletion.ReadDirectory(store.MediaRoot), leftover.Relative,
                OwnedFileDeletion.ReadFile(Path.Combine(store.MediaRoot, leftover.Relative)));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { throw new FindException(409, "leftover-not-removable"); }
        return List(store);
    }
}
