using System.Reflection;

namespace Dvr.Host;

// A new version may change the database so that the old one can't read it. So the first start of another version keeps
// a copy from just before: with it and the old installer, an update can be undone.
internal static class BeforeUpdate
{
    private const string Mark = "last-version.txt", Kept = "before-update.sqlite3";

    internal static string Version { get; } = typeof(BeforeUpdate).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";
    // Two builds can carry the same version number.
    private static string Build => Version + " " + typeof(BeforeUpdate).Module.ModuleVersionId;

    internal static void Copy(string stateRoot, string? build = null)
    {
        build ??= Build;
        string folder = Path.Combine(stateRoot, "backups", "update"), mark = Path.Combine(folder, Mark), database = Path.Combine(stateRoot, "dvr.sqlite3"), made = Path.Combine(folder, "before-update.part");
        try
        {
            if (File.Exists(mark) && File.ReadAllText(mark) == build) return;
            Directory.CreateDirectory(folder);
            // Without room for a copy the DVR still has to start: recordings come first.
            if (File.Exists(database) && Volumes.FreeBytes(folder) > 3 * new FileInfo(database).Length)
            {
                // Nobody else has it open yet, so once the last writes are in the file a plain copy is whole. A tidy copy
                // through the database takes half a minute with a big guide, and Windows stops a service that starts that slowly.
                using (var old = new NativeSqlite(database)) old.Scalar<long>("PRAGMA wal_checkpoint(TRUNCATE)");
                if (File.Exists(database + "-wal") && new FileInfo(database + "-wal").Length > 0) return;
                File.Copy(database, made, overwrite: true);
                File.Move(made, Path.Combine(folder, Kept), overwrite: true);
            }
            File.WriteAllText(mark, build);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NativeSqliteException) { }
    }
}
