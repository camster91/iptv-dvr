using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Dvr.Host;

// What Windows calls a file's identity: which file this is, whatever it's named now. Linux and macOS give a file a
// number, but use the number again after a delete. The moment it was made goes with it, so a new file is never
// taken for the old one.
[UnsupportedOSPlatform("windows")]
internal static class UnixFiles
{
    internal readonly record struct Entry(ulong Device, ulong Number, uint Mode, uint Links, uint Owner, long? BornNs)
    {
        internal bool Directory => (Mode & 0xF000) == 0x4000;
        internal bool Regular => (Mode & 0xF000) == 0x8000;
        internal bool Link => (Mode & 0xF000) == 0xA000;
        internal FileIdentity Identity => new(
            BornNs is { } born ? born.ToString("X16", CultureInfo.InvariantCulture) : Device.ToString("X8", CultureInfo.InvariantCulture),
            Number.ToString("X16", CultureInfo.InvariantCulture));
    }

    private const int AtCurrentFolder = -100, NoFollow = 0x100, EmptyPath = 0x1000;

    // Never follows a link at the end of the path: the link itself is what gets described.
    internal static Entry Describe(string path)
    {
        var buffer = new byte[256];
        if (OperatingSystem.IsMacOS()) Check(RuntimeInformation.ProcessArchitecture == Architecture.X64 ? MacLstatX64(path, buffer) : MacLstat(path, buffer));
        else Check(Statx(AtCurrentFolder, path, NoFollow, 0xFFF, buffer));
        return Parse(buffer);
    }

    internal static Entry Describe(SafeFileHandle handle)
    {
        var buffer = new byte[256];
        if (OperatingSystem.IsMacOS()) Check(RuntimeInformation.ProcessArchitecture == Architecture.X64 ? MacFstatX64(handle, buffer) : MacFstat(handle, buffer));
        else
        {
            var held = false;
            try { handle.DangerousAddRef(ref held); Check(Statx((int)handle.DangerousGetHandle(), "", EmptyPath, 0xFFF, buffer)); }
            finally { if (held) handle.DangerousRelease(); }
        }
        return Parse(buffer);
    }

    internal static ulong Device(string path) => Describe(Real(path)).Device;
    internal static uint User => geteuid();

    private static Entry Parse(byte[] b)
    {
        long L(int at) => BitConverter.ToInt64(b, at); uint U(int at) => BitConverter.ToUInt32(b, at);
        if (OperatingSystem.IsMacOS())
            return new(U(0), (ulong)L(8), BitConverter.ToUInt16(b, 4), BitConverter.ToUInt16(b, 6), U(16),
                L(80) > 0 ? L(80) * 1_000_000_000 + L(88) : null);
        var hasBirth = (U(0) & 0x800) != 0 && L(80) != 0;
        return new((ulong)U(136) << 32 | U(140), (ulong)L(32), BitConverter.ToUInt16(b, 28), U(16), U(20),
            hasBirth ? L(80) * 1_000_000_000 + U(88) : null);
    }

    // The path with every link in it followed.
    internal static string Real(string path)
    {
        var found = realpath(path, IntPtr.Zero);
        if (found == IntPtr.Zero) throw Failure();
        try { return Marshal.PtrToStringUTF8(found)!; }
        finally { free(found); }
    }

    // Folders in the settings may go through a link (on macOS even /tmp and /var are one). The real place is
    // looked up once at the start; after that, a link that turns up on the way is a reason to stop.
    internal static string RealFolder(string path)
    {
        var at = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); var rest = new Stack<string>();
        while (!Path.Exists(at) && Path.GetDirectoryName(at) is { } parent) { rest.Push(Path.GetFileName(at)); at = parent; }
        try { at = Real(at); } catch (Win32Exception) { }
        return rest.Aggregate(at, Path.Combine);
    }

    // True when no link is on the way. Some Macs store accented letters differently from how they were typed.
    internal static bool Straight(string path) => Path.GetDirectoryName(path) is not { } parent ||
        string.Equals(Real(parent).Normalize(NormalizationForm.FormC), parent.Normalize(NormalizationForm.FormC),
            OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void Check(int result) { if (result != 0) throw Failure(); }

    // The rest of the DVR knows "file not found" and "folder not found" by their Windows numbers, 2 and 3.
    private static Win32Exception Failure() => Marshal.GetLastPInvokeError() switch
    {
        20 => new Win32Exception(3, "ENOTDIR"),
        var error => new Win32Exception(error)
    };

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int MacLstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);
    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int MacLstatX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int MacFstat(SafeFileHandle handle, byte[] buffer);
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int MacFstatX64(SafeFileHandle handle, byte[] buffer);
    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);
    [DllImport("libc")] private static extern void free(IntPtr memory);
    [DllImport("libc")] private static extern uint geteuid();
}
