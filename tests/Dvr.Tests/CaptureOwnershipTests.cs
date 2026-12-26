using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Dvr.Host;
using Microsoft.Win32.SafeHandles;

internal static class CaptureOwnershipTests
{
    internal const string WaitArgument = "--dvr-tests-owned-capture-wait";

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("capture-native-forget-and-replacement", ForgetAndReplacement);
        yield return ("capture-native-exit-handle-and-supervisor-disposal", Lifetime);
        yield return ("capture-native-expired-observation-refresh", Expiration);
        yield return ("capture-native-callback-failures-close-child", CallbackFailures);
        if (OperatingSystem.IsWindows()) yield return ("capture-is-recognised-before-windows-can-list-its-modules", JustStarted);
    }

    // On a busy PC the recorder's ffmpeg was asked for its modules too early, and killed because there were none yet.
    // A process that is started but held still stays in exactly that state.
    private static void JustStarted()
    {
        var program = Path.Combine(Environment.SystemDirectory, "ping.exe");
        var info = new StartInfo { Size = Marshal.SizeOf<StartInfo>() };
        Require(CreateProcess(program, null, 0, 0, false, 0x08000004, 0, null, ref info, out var made), "could not start the fixture");
        try
        {
            using var process = Process.GetProcessById(made.ProcessId);
            string? module = null;
            try { module = process.MainModule?.FileName; } catch (Win32Exception) { }
            Require(module is null, "the fixture is already past the moment this is about");
            Require(ProcessSupervisor.Runs(process, program), "a recorder that had just started was not recognised");
        }
        finally { TerminateProcess(made.Process, 1); CloseHandle(made.Thread); CloseHandle(made.Process); }
        using var self = Process.GetCurrentProcess();
        Require(ProcessSupervisor.Runs(self, self.MainModule!.FileName) && !ProcessSupervisor.Runs(self, program), "another program was taken for the recorder");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartInfo { public int Size; public nint A, B, C; public int D, E, F, G, H, I, J, K; public short L, M; public nint N, O, P, Q; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Made { public nint Process, Thread; public int ProcessId, ThreadId; }
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string program, string? command, nint a, nint b, bool inherit, uint flags, nint environment, string? folder, ref StartInfo start, out Made made);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    private static void ForgetAndReplacement()
    {
        using var supervisor = new ProcessSupervisor();
        Require(supervisor.ObserveCapture() is null, "Empty registry returned an observation");
        Require(!supervisor.ValidateCapture(null), "Null observation validated");
        using var first = new OwnedChild();
        first.Start(supervisor, 1);
        var old = Observe(supervisor);
        Require(old.Identity == first.Identity, "Observation changed the actual identity");
        supervisor.ForgetCapture(first.Process!);
        Require(supervisor.ObserveCapture() is null, "Forgotten entry remained observable");
        Require(!supervisor.ValidateCapture(old), "Forgotten token validated");

        using var replacement = new OwnedChild();
        replacement.Start(supervisor, 2);
        var current = Observe(supervisor);
        Require(current.Identity == replacement.Identity && current.Identity.Generation == 2,
            "Replacement identity was not registered");
        Require(current.Identity.ChildPid != old.Identity.ChildPid, "Simultaneously live children shared a PID");
        supervisor.ForgetCapture(first.Process!);
        Require(supervisor.ValidateCapture(current), "Old cleanup removed the replacement");
        Require(!supervisor.ValidateCapture(old), "Old token validated against replacement");
    }

    private static void Lifetime()
    {
        using var supervisor = new ProcessSupervisor();
        using var exited = new OwnedChild();
        exited.Start(supervisor, 1);
        var exitToken = Observe(supervisor);
        exited.Process!.Kill();
        exited.WaitClosed();
        Require(supervisor.ObserveCapture() is null && !supervisor.ValidateCapture(exitToken),
            "Exited child remained healthy");
        supervisor.ForgetCapture(exited.Process);
        exited.Process.Dispose();
        Require(!supervisor.ValidateCapture(exitToken), "Disposed exited child validated");

        using var closedHandle = new OwnedChild();
        closedHandle.Start(supervisor, 2);
        var handleToken = Observe(supervisor);
        closedHandle.Process!.Dispose();
        Require(handleToken.Handle.IsClosed, "Process disposal did not close the registered SafeHandle");
        Require(closedHandle.IsLive, "Handle disposal unexpectedly stopped the child");
        Require(supervisor.ObserveCapture() is null && !supervisor.ValidateCapture(handleToken),
            "Closed registered handle remained healthy");
        supervisor.Dispose();
        closedHandle.WaitClosed(); // Job close, without a fixture kill, must stop its worker.

        using var otherSupervisor = new ProcessSupervisor();
        using var live = new OwnedChild();
        live.Start(otherSupervisor, 1);
        var liveToken = Observe(otherSupervisor);
        otherSupervisor.Dispose();
        Require(otherSupervisor.ObserveCapture() is null && !otherSupervisor.ValidateCapture(liveToken),
            "Disposed supervisor remained healthy");
        live.WaitClosed(); // Retained witness verifies native exit before cleanup can intervene.
    }

    private static void Expiration()
    {
        using var supervisor = new ProcessSupervisor();
        using var child = new OwnedChild();
        child.Start(supervisor, 1);
        var old = Observe(supervisor);
        Thread.Sleep(5100);
        Require(old.Expired, "Observation did not expire after 5.1 seconds");
        Require(child.IsLive, "Expiration fixture exited prematurely");
        Require(!supervisor.ValidateCapture(old), "Expired observation validated");
        var fresh = Observe(supervisor);
        Require(fresh.Identity == old.Identity && ReferenceEquals(fresh.Handle, old.Handle),
            "Refresh changed the registration");
        Require(!ReferenceEquals(fresh, old), "Refresh reused the expired observation");
        Require(!supervisor.ValidateCapture(old), "Refresh revived the old observation");
    }

    private static void CallbackFailures()
    {
        foreach (var failAssigned in new[] { true, false })
        {
            using var supervisor = new ProcessSupervisor();
            using var child = new OwnedChild();
            var expected = new InvalidOperationException("owned-capture-callback-failure");
            var assigned = false;
            var persisted = false;
            var verifiedClosed = false;
            Exception? actual = null;
            try
            {
                child.Start(supervisor, 1,
                    onAssigned: () =>
                    {
                        assigned = true;
                        Require(child.IsLive, "Assigned callback child was already dead");
                        if (failAssigned) throw expected;
                    },
                    persist: process =>
                    {
                        persisted = true;
                        var identity = Identity(process, 1);
                        Require(child.IsLive, "Persist callback child was already dead");
                        throw expected;
                    },
                    onVerifiedClosed: () => verifiedClosed = true);
            }
            catch (Exception error) { actual = error; }
            Require(ReferenceEquals(actual, expected), "Start did not propagate the exact callback failure");
            Require(assigned && persisted == !failAssigned, "Wrong callback path exercised");
            Require(verifiedClosed, "Start did not report verified closure");
            child.WaitClosed(); // Independent native witness survives Start disposing Process.
            Require(supervisor.ObserveCapture() is null, "Failed start left a healthy registration");
        }
    }

    private static CaptureOwnershipObservation Observe(ProcessSupervisor supervisor)
    {
        var observation = supervisor.ObserveCapture();
        Require(observation is not null && supervisor.ValidateCapture(observation),
            "Actual Job-assigned child did not validate");
        return observation!;
    }

    private static CaptureWorkerIdentity Identity(Process child, long generation)
    {
        using var owner = Process.GetCurrentProcess();
        return new("native-fixture-lease", "native-fixture-job", 1,
            owner.Id, Birth(owner), "capture", generation, child.Id, Birth(child),
            Path.GetFullPath(child.MainModule?.FileName
                ?? throw new InvalidOperationException("Child executable path unavailable")));
    }

    private static long Birth(Process process) =>
        new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();

    private static ProcessStartInfo FixtureStart()
    {
        var assembly = Path.GetFullPath(typeof(CaptureOwnershipTests).Assembly.Location);
        Require(File.Exists(assembly) && string.Equals(Path.GetDirectoryName(assembly),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)),
            StringComparison.OrdinalIgnoreCase), "Test assembly is not in the current application directory");
        var executable = Path.GetFullPath(Environment.ProcessPath
            ?? throw new InvalidOperationException("Current executable path unavailable"));
        var isDotnet = string.Equals(Path.GetFileName(executable), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", StringComparison.OrdinalIgnoreCase);
        if (!isDotnet && !string.Equals(executable, OperatingSystem.IsWindows() ? Path.ChangeExtension(assembly, ".exe") : Path.ChangeExtension(assembly, null), StringComparison.OrdinalIgnoreCase))
        {
            // Resolve the runtime hosting this process; never search PATH or guess a private installation.
            var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
            executable = Path.Combine(runtime.Parent?.Parent?.Parent?.FullName
                ?? throw new InvalidOperationException("Cannot resolve current runtime root"), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            isDotnet = true;
        }
        Require(File.Exists(executable), "Native test host executable missing");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (isDotnet) start.ArgumentList.Add(assembly);
        start.ArgumentList.Add(WaitArgument);
        return start;
    }

    // Duplicate only the handle supplied by Start's onStarted callback. No PID lookup/adoption.
    private sealed class OwnedChild : IDisposable
    {
        internal Process? Process { get; private set; }
        internal CaptureWorkerIdentity? Identity { get; private set; }
        private SafeProcessHandle? witness;
        private Process? other; // The same, where there are no handles to copy.

        internal void Start(ProcessSupervisor supervisor, long generation,
            Action? onAssigned = null, Func<Process, CaptureWorkerIdentity?>? persist = null,
            Action? onVerifiedClosed = null)
        {
            var returned = supervisor.Start(FixtureStart(), "capture", onStarted: process =>
            {
                Process = process;
                if (!OperatingSystem.IsWindows()) other = System.Diagnostics.Process.GetProcessById(process.Id);
                else if (!DuplicateHandle(GetCurrentProcess(), process.SafeHandle, GetCurrentProcess(),
                    out var duplicate, 0, false, 2))
                {
                    var error = Marshal.GetLastWin32Error();
                    duplicate?.Dispose();
                    throw new Win32Exception(error);
                }
                else witness = duplicate;
                // Process.Start can precede module enumeration readiness. Wait
                // for this private child mode before claiming a healthy fixture.
                var ready = process.StandardOutput.ReadLineAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Require(ready == "dvr-tests-owned-capture-ready", "Owned wait fixture did not become ready");
                process.Refresh();
            }, onAssigned: onAssigned, onVerifiedClosed: onVerifiedClosed,
                persistedCapture: persist ?? (process => Identity = CaptureOwnershipTests.Identity(process, generation)));
            Require(ReferenceEquals(returned, Process), "Start returned a different Process object");
        }

        internal bool IsLive => Wait(0) == 0x102;
        internal void WaitClosed() => Require(Wait(2000) == 0, "Owned child did not exit within two seconds");

        private uint Wait(uint milliseconds)
        {
            if (other is not null) return other.WaitForExit((int)milliseconds) ? 0u : 0x102u;
            Require(witness is { IsInvalid: false, IsClosed: false }, "Owned witness unavailable");
            var result = WaitForSingleObject(witness!, milliseconds);
            if (result == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            Require(result == 0 || result == 0x102, "Unexpected native process wait result");
            return result;
        }

        public void Dispose()
        {
            try
            {
                if (other is not null)
                {
                    if (IsLive) other.Kill();
                    WaitClosed();
                }
                if (witness is { IsInvalid: false, IsClosed: false })
                {
                    if (IsLive && !TerminateProcess(witness, 1))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (IsLive) throw new Win32Exception(error);
                    }
                    WaitClosed();
                }
            }
            finally
            {
                witness?.Dispose();
                other?.Dispose();
                Process?.Dispose();
            }
        }
    }

    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeProcessHandle source,
        IntPtr targetProcess, out SafeProcessHandle target, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}
