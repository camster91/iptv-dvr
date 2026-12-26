using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Dvr.Host;

internal static class OwnedFileDeletion
{
    internal static FileIdentity ReadDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            var found = UnixFiles.Describe(path);
            if (found.Link) throw new InvalidOperationException("storage-root-reparse-point");
            if (!found.Directory) throw new Win32Exception(3);
            if (!UnixFiles.Straight(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))) throw new InvalidOperationException("storage-root-resolves-elsewhere");
            return found.Identity;
        }
        using var handle = Open(path, directory: true, delete: false);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("storage-root-reparse-point");
        var expected = Path.GetFullPath(path).TrimEnd('\\'); var resolved = FinalPath(handle).TrimEnd('\\');
        if (!resolved.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("storage-root-resolves-elsewhere");
        return Read(handle);
    }

    internal static FileIdentity ReadFile(string path)
    {
        if (!OperatingSystem.IsWindows()) return UnixFiles.Describe(path).Identity;
        using var handle = Open(path, directory: false, delete: false); return Read(handle);
    }

    // Outside Windows an open file doesn't know its own path, so the path is asked which file it leads to.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static bool Leads(string path, FileIdentity identity)
    {
        var full = Path.GetFullPath(path);
        return UnixFiles.Straight(full) && UnixFiles.Describe(full) is { Regular: true } entry && entry.Identity == identity;
    }

    internal static FileIdentity VerifyOpenFile(FileStream stream, string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            var open = UnixFiles.Describe(stream.SafeFileHandle).Identity;
            return Leads(path, open) ? open : throw new InvalidOperationException("published-file-outside-root");
        }
        if (!FinalPath(stream.SafeFileHandle).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("published-file-outside-root");
        return Read(stream.SafeFileHandle);
    }

    // Rename the verified open file, with no replacement. Plex may be scanning this
    // directory while the DVR publishes its first playable segment.
    internal static bool TryPublishOwned(string root, FileIdentity rootId, string stage, FileIdentity id, long bytes, string filename)
    {
        var published=Path.GetFullPath(Path.Combine(root,filename));
        if (Path.GetFileName(stage)!=stage || filename.Contains("..",StringComparison.Ordinal) ||
            !published.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("outside-root");
        if (!OperatingSystem.IsWindows())
        {
            if (ReadDirectory(root)!=rootId) throw new InvalidOperationException("storage-root-identity-changed");
            var staged=Path.Combine(root,stage);
            if (!Leads(staged,id) || new FileInfo(staged).Length!=bytes) throw new InvalidOperationException("published-file-identity-changed");
            if (Path.Exists(published)) return false;
            if (!UnixFiles.Straight(published)) throw new InvalidDataException("outside-root");
            try { File.Move(staged,published,overwrite:false); return true; }
            catch (IOException) when (Path.Exists(published)) { return false; }
        }
        using var directory=Open(root,directory:true,delete:false,allowRename:false);
        if (Read(directory)!=rootId || !FinalPath(directory).Equals(root,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("storage-root-identity-changed");
        var stagedPath=Path.Combine(root,stage);
        using var file=Open(stagedPath,directory:false,delete:true);
        if (Read(file)!=id || RandomAccess.GetLength(file)!=bytes || !FinalPath(file).Equals(stagedPath,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("published-file-identity-changed");
        var target=Encoding.Unicode.GetBytes(published);
        var lengthOffset=IntPtr.Size*2; // FILE_RENAME_INFO: flags, aligned HANDLE, DWORD length, WCHAR name[].
        var info=new byte[lengthOffset+4+target.Length+2];
        BitConverter.GetBytes(target.Length).CopyTo(info,lengthOffset);
        target.CopyTo(info,lengthOffset+4);
        if (SetRenameInformation(file,3,info,(uint)info.Length)) return true;
        var error=Marshal.GetLastWin32Error();
        if (error is 80 or 183) return false;
        throw new Win32Exception(error);
    }

    internal static FileStream OpenVerifiedRead(string path, FileIdentity expected, long length)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!OperatingSystem.IsWindows())
                return UnixFiles.Describe(stream.SafeFileHandle).Identity == expected && stream.Length == length && Leads(path, expected)
                    ? stream : throw new InvalidOperationException("published-file-identity-changed");
            if (Read(stream.SafeFileHandle) != expected || stream.Length != length ||
                !FinalPath(stream.SafeFileHandle).Equals(path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("published-file-identity-changed");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static void Delete(string root, FileIdentity expectedRoot, string relative, FileIdentity expectedFile)
    {
        if (Path.IsPathRooted(relative) || relative.Contains("..", StringComparison.Ordinal)) throw new InvalidOperationException("outside-root");
        if (!OperatingSystem.IsWindows())
        {
            if (ReadDirectory(root) != expectedRoot) throw new InvalidOperationException("storage-root-identity-changed");
            var doomed = Path.GetFullPath(Path.Combine(root, relative));
            var entry = UnixFiles.Describe(doomed);
            if (entry.Link) throw new InvalidOperationException("published-file-reparse-point");
            if (!doomed.StartsWith(Path.TrimEndingDirectorySeparator(root) + "/", StringComparison.Ordinal) || !UnixFiles.Straight(doomed))
                throw new InvalidOperationException("published-file-outside-root");
            if (!entry.Regular || entry.Identity != expectedFile) throw new InvalidOperationException("published-file-identity-changed");
            File.Delete(doomed);
            return;
        }
        using var rootHandle = Open(root, directory: true, delete: false);
        if (Read(rootHandle) != expectedRoot) throw new InvalidOperationException("storage-root-identity-changed");
        var rootFinal = FinalPath(rootHandle).TrimEnd('\\') + "\\";
        var target = Path.GetFullPath(Path.Combine(root, relative));
        using var fileHandle = Open(target, directory: false, delete: true);
        if (Read(fileHandle) != expectedFile) throw new InvalidOperationException("published-file-identity-changed");
        var fileFinal = FinalPath(fileHandle);
        if (!fileFinal.StartsWith(rootFinal, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("published-file-outside-root");
        if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("published-file-reparse-point");
        var disposition = new FILE_DISPOSITION_INFO { DeleteFile = true };
        if (!SetFileInformationByHandle(fileHandle, 4, ref disposition, (uint)Marshal.SizeOf<FILE_DISPOSITION_INFO>())) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static SafeFileHandle Open(string path, bool directory, bool delete, bool allowRename=true)
    {
        var access = 0x80u | (delete ? 0x00010000u : 0u); // FILE_READ_ATTRIBUTES | DELETE
        var flags = 0x00200000u; // FILE_FLAG_OPEN_REPARSE_POINT
        if (directory) flags |= 0x02000000u; // FILE_FLAG_BACKUP_SEMANTICS
        var handle = CreateFile(path, access, delete ? 0u : allowRename ? 0x7u : 0x3u, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error()); return handle;
    }

    private static FileIdentity Read(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new FileIdentity(info.VolumeSerialNumber.ToString("X8", System.Globalization.CultureInfo.InvariantCulture), ((ulong)info.FileIndexHigh << 32 | info.FileIndexLow).ToString("X16", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768); var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error());
        return buffer.ToString().Replace("\\\\?\\", "", StringComparison.Ordinal);
    }

    [StructLayout(LayoutKind.Sequential)] private struct BY_HANDLE_FILE_INFORMATION { public uint FileAttributes; public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime; public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow; }
    [StructLayout(LayoutKind.Sequential)] private struct FILE_DISPOSITION_INFO { [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile; }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out BY_HANDLE_FILE_INFORMATION info);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref FILE_DISPOSITION_INFO info, uint size);
    [DllImport("kernel32.dll",EntryPoint="SetFileInformationByHandle",SetLastError=true)]
    private static extern bool SetRenameInformation(SafeFileHandle file,int infoClass,byte[] info,uint size);
}

internal sealed record FileIdentity(string Volume, string FileId);
