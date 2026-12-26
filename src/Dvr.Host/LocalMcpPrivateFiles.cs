using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Dvr.Host;

// Administrator/SYSTEM compromise is outside this capability's threat model.
// Existing grants to those two SIDs are allowed; ownership must still be ours.
// New directories grant only the current SID, including inheritance to children.
internal static class LocalMcpPrivateFiles
{
    private const uint ReadControl = 0x00020000;
    private const uint ReadAttributes = 0x80;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint DirectoryAttribute = 0x10;
    private const uint ReparseAttribute = 0x400;

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier Owner()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("machine-key-unavailable");
    }

    // Outside Windows: ours, no link, and nobody else may even look.
    [UnsupportedOSPlatform("windows")]
    private static void Validate(UnixFiles.Entry entry, bool directory)
    {
        if ((directory ? !entry.Directory : !entry.Regular || entry.Links != 1) || entry.Owner != UnixFiles.User || (entry.Mode & 0x3F) != 0)
            throw new InvalidOperationException("machine-key-unavailable");
    }

    internal static FileStream CreateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.WriteThrough };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    // Keeps the checked folder from being swapped while it is in use. Outside Windows there is nothing to hold on to.
    internal static IDisposable? OpenDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return OpenDirectory(path, Owner());
        Validate(UnixFiles.Describe(path), directory: true);
        return null;
    }

    internal static FileStream? OpenCredential(string path)
    {
        if (OperatingSystem.IsWindows()) return OpenCredential(path, Owner());
        FileStream file;
        try { Validate(UnixFiles.Describe(path), directory: false); file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { return null; }
        try { Validate(UnixFiles.Describe(file.SafeFileHandle), directory: false); return file; }
        catch { file.Dispose(); throw; }
    }

    internal static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) CreateDirectory(path, Owner());
        else if (!Directory.Exists(path)) Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal static void Validate(SafeFileHandle handle, bool directory)
    {
        if (OperatingSystem.IsWindows()) Validate(handle, Owner(), directory);
        else Validate(UnixFiles.Describe(handle), directory);
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle OpenDirectory(string path, SecurityIdentifier owner)
    {
        var handle = CreateFileW(path, ReadControl | ReadAttributes, 3, IntPtr.Zero,
            3, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }
        try { Validate(handle, owner, directory: true); return handle; }
        catch { handle.Dispose(); throw; }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream? OpenCredential(string path, SecurityIdentifier owner)
    {
        // FileShare.None: access/share failures are failures, not absence.
        var handle = CreateFileW(path, 0x80000000 | ReadControl | ReadAttributes,
            0, IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == 2) return null;
            throw new Win32Exception(error);
        }
        try
        {
            Validate(handle, owner, directory: false);
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateDirectory(string path, SecurityIdentifier owner)
    {
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        var binary = security.GetSecurityDescriptorBinaryForm();
        var descriptor = Marshal.AllocHGlobal(binary.Length);
        try
        {
            Marshal.Copy(binary, 0, descriptor, binary.Length);
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = descriptor
            };
            if (!CreateDirectoryW(path, ref attributes))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 183) throw new Win32Exception(error);
            }
        }
        finally { Marshal.FreeHGlobal(descriptor); }
        // An existing/racing directory is never repaired here; caller validates it.
    }

    [SupportedOSPlatform("windows")]
    private static void Validate(SafeFileHandle handle, SecurityIdentifier owner, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & ReparseAttribute) != 0 ||
            ((info.Attributes & DirectoryAttribute) != 0) != directory ||
            (!directory && info.Links != 1))
            throw new InvalidOperationException("machine-key-unavailable");

        var error = GetSecurityInfo(handle, 1, 1 | 4, out _, out _, out _, out _, out var descriptor);
        if (error != 0) throw new Win32Exception((int)error);
        try
        {
            var length = GetSecurityDescriptorLength(descriptor);
            if (length == 0 || length > 65536)
                throw new InvalidOperationException("machine-key-unavailable");
            var bytes = new byte[(int)length];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var security = new RawSecurityDescriptor(bytes, 0);
            var actualOwner = security.Owner;
            if (actualOwner is null || !owner.Equals(actualOwner) || security.DiscretionaryAcl is null ||
                (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0)
                throw new InvalidOperationException("machine-key-unavailable");
            var hasOwnerGrant = false;
            foreach (GenericAce ace in security.DiscretionaryAcl)
            {
                // Reject unfamiliar/object/callback/deny ACEs rather than guessing
                // their effective permissions. Include inherit-only ACEs in scrutiny.
                if (ace is not CommonAce common || common.IsCallback ||
                    common.AceQualifier != AceQualifier.AccessAllowed)
                    throw new InvalidOperationException("machine-key-unavailable");
                var sid = common.SecurityIdentifier;
                if (!owner.Equals(sid) &&
                    !sid.IsWellKnown(WellKnownSidType.LocalSystemSid) &&
                    !sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                    throw new InvalidOperationException("machine-key-unavailable");
                if (owner.Equals(sid) && (common.AceFlags & AceFlags.InheritOnly) == 0 && common.AccessMask != 0)
                    hasOwnerGrant = true;
            }
            if (!hasOwnerGrant) throw new InvalidOperationException("machine-key-unavailable");
        }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        internal int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Access;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Write;
        internal uint Volume;
        internal uint SizeHigh;
        internal uint SizeLow;
        internal uint Links;
        internal uint IndexHigh;
        internal uint IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes security);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
