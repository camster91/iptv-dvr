using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Dvr.Host;

internal static class AclGuard
{
    public static void EnsureCurrentUserOnly(string path)
    {
#if DEBUG
        if (string.Equals(Environment.GetEnvironmentVariable("DVR_TEST_SKIP_ACL"), "true", StringComparison.OrdinalIgnoreCase)) return;
#endif
        if (!OperatingSystem.IsWindows())
        {
            // Some mounted folders can't hold permissions. The secrets in there are encrypted either way.
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return;
        }
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new InvalidOperationException("windows-user-sid-unavailable");
        if (IsCurrentUserOnly(path, sid)) return;

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"))
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(path);
        start.ArgumentList.Add("/inheritance:r");
        start.ArgumentList.Add("/grant:r");
        start.ArgumentList.Add($"*{sid.Value}:(OI)(CI)F");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("acl-tool-start-failed");
        if (!process.WaitForExit(10_000)) throw new InvalidOperationException("state-acl-hardening-timeout");
        if (process.ExitCode != 0) throw new InvalidOperationException("state-acl-hardening-failed");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsCurrentUserOnly(string path, SecurityIdentifier sid)
    {
        var acl = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        if (!acl.AreAccessRulesProtected) return false;
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        return rules.Count == 1 && rules[0] is FileSystemAccessRule rule &&
            rule.IdentityReference.Equals(sid) && rule.AccessControlType == AccessControlType.Allow &&
            rule.FileSystemRights == FileSystemRights.FullControl &&
            rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) &&
            rule.PropagationFlags == PropagationFlags.None;
    }
}
