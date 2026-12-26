using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Dvr.Host;

// Windows comes with SQLite (winsqlite3.dll) and that one is used there. Everywhere else the copy that ships with the
// app is used, and the system's own only when that is missing.
internal static class SqliteLibrary
{
    internal const string Name = "winsqlite3.dll";

    // DVR_SQLITE=bundled uses the app's own copy on Windows as well, which is how the tests check it.
    internal static bool Bundled => !OperatingSystem.IsWindows() ||
        string.Equals(Environment.GetEnvironmentVariable("DVR_SQLITE"), "bundled", StringComparison.OrdinalIgnoreCase);

#pragma warning disable CA2255 // The library has to be chosen before the first database call, wherever that comes from.
    [ModuleInitializer]
    internal static void Choose() => NativeLibrary.SetDllImportResolver(typeof(SqliteLibrary).Assembly, Resolve);
#pragma warning restore CA2255

    internal static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? search)
    {
        if (name != Name || !Bundled) return IntPtr.Zero;
        string[] names = OperatingSystem.IsWindows() ? ["e_sqlite3"] : OperatingSystem.IsMacOS()
            ? ["e_sqlite3", "libsqlite3.dylib"] : ["e_sqlite3", "libsqlite3.so.0"];
        foreach (var candidate in names)
            if (NativeLibrary.TryLoad(candidate, typeof(SqliteLibrary).Assembly, null, out var handle)) return handle;
        throw new DllNotFoundException("sqlite-library-missing");
    }
}
