using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Dvr.Host;

internal sealed class ProcessSupervisor : IDisposable
{
    private readonly IntPtr job;
    private readonly object ownershipGate = new();
    private readonly List<CaptureOwnershipObservation> captures = new();
    private bool disposed;
    private readonly long ownerStartedMs = ReadOwnerStartedMs();

    private static long ReadOwnerStartedMs()
    {
        using var owner = Process.GetCurrentProcess();
        return new DateTimeOffset(owner.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
    }

    // No caller callback, SQLite operation, enumeration or wait with a nonzero
    // timeout is permitted while ownershipGate is held.
    internal CaptureOwnershipObservation? ObserveCapture()
    {
        if (!Monitor.TryEnter(ownershipGate)) return null;
        try
        {
            if (captures.FirstOrDefault(Live) is not { } entry) return null;
            // Observations have their own freshness clock, but retain the exact
            // registered SafeHandle and immutable identity.
            return new(entry.Identity, entry.Handle);
        }
        finally { Monitor.Exit(ownershipGate); }
    }

    // Native membership of this Job only; no external/old-host census.
    internal bool IsEmpty
    {
        get
        {
            lock (ownershipGate)
            {
                if (disposed) return false;
                if (!OperatingSystem.IsWindows()) return !children.Exists(Running);
                if (job == IntPtr.Zero) return false;
                return QueryInformationJobObject(job, 1, out var accounting,
                    (uint)Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), out _)
                    && accounting.ActiveProcesses == 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime, TotalKernelTime;
        public long ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass,
        out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info, uint length, out uint returnLength);

    internal bool ValidateCapture(CaptureOwnershipObservation? observation)
    {
        if (observation is null || observation.Expired || !Monitor.TryEnter(ownershipGate)) return false;
        try
        {
            return captures.Any(entry => ReferenceEquals(entry.Handle, observation.Handle)
                && entry.Identity == observation.Identity && Live(entry));
        }
        finally { Monitor.Exit(ownershipGate); }
    }

    // Whether this process was started from that file. On a busy PC Windows can't list a new process's modules for a
    // moment, but it knows the program file from the very start. The module name is still asked for, because it keeps
    // the path as it was started when that goes through a linked folder.
    internal static bool Runs(Process process, string path)
    {
        var expected = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows()) return RunsElsewhere(process, expected);
        for (var tries = 0; ; tries++)
        {
            var name = new System.Text.StringBuilder(32_768); var length = name.Capacity;
            if (QueryFullProcessImageName(process.SafeHandle, 0, name, ref length) && expected.Equals(name.ToString(), StringComparison.OrdinalIgnoreCase)) return true;
            try { if (process.MainModule?.FileName is { Length: > 0 } module) return expected.Equals(Path.GetFullPath(module), StringComparison.OrdinalIgnoreCase); }
            catch (Win32Exception) { }
            if (tries == 40 || process.HasExited) return false;
            Thread.Sleep(50);
        }
    }

    // Programs are often installed as a link (Homebrew does this), and the system reports where it leads.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static bool RunsElsewhere(Process process, string expected)
    {
        try { return process.MainModule?.FileName is { Length: > 0 } running && running.Equals(UnixFiles.Real(expected), StringComparison.Ordinal); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return false; }
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(Microsoft.Win32.SafeHandles.SafeProcessHandle process, uint flags, System.Text.StringBuilder name, ref int length);

    // Linux and macOS have no job objects, so the DVR keeps its own list of what it started. Each entry is a second
    // view of the process, because whoever started it closes theirs.
    private readonly List<Process> children = new();

    private static bool Running(Process process)
    {
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; }
    }

    private void Follow(Process process)
    {
        Process own;
        try { own = Process.GetProcessById(process.Id); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return; } // Already gone.
        lock (ownershipGate)
        {
            children.RemoveAll(child => { if (Running(child)) return false; child.Dispose(); return true; });
            children.Add(own);
        }
    }

    private bool Live(CaptureOwnershipObservation entry) => !disposed
        && !entry.Handle.IsClosed && !entry.Handle.IsInvalid && (OperatingSystem.IsWindows() ? InJob(entry)
            : children.Exists(child => child.Id == entry.Identity.ChildPid && Running(child)));

    private bool InJob(CaptureOwnershipObservation entry) => true
        && WaitForSingleObject(entry.Handle, 0) == 0x00000102
        && IsProcessInJob(entry.Handle, job, out var member) && member;

    private void RegisterCapture(Process process, CaptureWorkerIdentity identity)
    {
        // Process metadata is inspected outside both the registry and DB gates.
        if (identity.Phase != "capture" || identity.Generation <= 0
            || identity.OwnerPid != Environment.ProcessId || identity.OwnerStartedMs != ownerStartedMs
            || identity.ChildPid != process.Id
            || identity.ChildStartedMs != new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds()
            // Outside Windows a process is only handed over once its program has started, and it may be a script.
            || OperatingSystem.IsWindows() && !Runs(process, identity.ChildPath))
            throw new InvalidOperationException("capture-registration-invalid");
        var entry = new CaptureOwnershipObservation(identity, process.SafeHandle);
        lock (ownershipGate)
        {
            captures.RemoveAll(existing => !Live(existing));
            if (!Live(entry) || captures.Count >= IngestPolicy.Max)
                throw new InvalidOperationException("capture-registration-unavailable");
            captures.Add(entry);
        }
    }

    internal void ForgetCapture(Process process)
    {
        lock (ownershipGate)
        {
            // Reference identity prevents an old generation's cleanup from
            // removing a replacement process, including PID reuse.
            captures.RemoveAll(entry => ReferenceEquals(entry.Handle, process.SafeHandle));
        }
    }

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool IsProcessInJob(Microsoft.Win32.SafeHandles.SafeProcessHandle process, IntPtr job, out bool member);
    public ProcessSupervisor()
    {
        if (!OperatingSystem.IsWindows()) return;
        job = CreateJobObject(IntPtr.Zero, null); if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION { BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = 0x00002000 } };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(); var pointer = Marshal.AllocHGlobal(size);
        try { Marshal.StructureToPtr(info, pointer, false); if (!SetInformationJobObject(job, 9, pointer, (uint)size)) throw new Win32Exception(Marshal.GetLastWin32Error()); }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    internal Process Start(ProcessStartInfo start,string phase,Action<Process>? onStarted=null,Action? onAssigned=null,Action? onVerifiedClosed=null,Func<Process,CaptureWorkerIdentity?>? persistedCapture=null)
    {
#if DEBUG
        var synthetic=string.Equals(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"),"true",StringComparison.OrdinalIgnoreCase);
        var injectedPhase=Environment.GetEnvironmentVariable("DVR_TEST_FINALIZER_UNCERTAIN_PHASE");
        var injectedPoint=Environment.GetEnvironmentVariable("DVR_TEST_FINALIZER_UNCERTAIN_POINT");
        var phaseInjection=synthetic&&string.Equals(injectedPhase,phase,StringComparison.OrdinalIgnoreCase);
        if((phase=="capture"&&string.Equals(Environment.GetEnvironmentVariable("DVR_TEST_PROCESS_START_UNCERTAIN"),"true",StringComparison.OrdinalIgnoreCase))||(phaseInjection&&string.Equals(injectedPoint,"start",StringComparison.OrdinalIgnoreCase)))throw new ProcessOwnershipUncertainException();
#endif
        var process = Process.Start(start) ?? throw new InvalidOperationException("worker-start-failed");
        try{onStarted?.Invoke(process);}catch{if(!StopStartedProcess(process,onVerifiedClosed)){process.Dispose();throw new ProcessOwnershipUncertainException();}process.Dispose();throw;}
#if DEBUG
        var injectAssignment=(phase=="capture"&&string.Equals(Environment.GetEnvironmentVariable("DVR_TEST_ASSIGNMENT_KILL_UNCERTAIN"),"true",StringComparison.OrdinalIgnoreCase))||(phaseInjection&&string.Equals(injectedPoint,"assignment",StringComparison.OrdinalIgnoreCase));
        if(injectAssignment)
        {
            // Exercise the fail-closed assignment/teardown path without leaving a
            // detached fixture process behind if the test runner itself fails.
            StopStartedProcess(process,onVerifiedClosed);
            process.Dispose();
            throw new ProcessOwnershipUncertainException();
        }
#endif
        if (!OperatingSystem.IsWindows()) Follow(process);
        else if (!AssignProcessToJobObject(job, process.Handle))
        {
            var code=Marshal.GetLastWin32Error();
            try{if(process.HasExited){onVerifiedClosed?.Invoke();return process;}}catch(InvalidOperationException){onVerifiedClosed?.Invoke();return process;}
            var closed=StopStartedProcess(process,onVerifiedClosed);
            process.Dispose();if(!closed)throw new ProcessOwnershipUncertainException();throw new Win32Exception(code);
        }
        try
        {
            onAssigned?.Invoke();
            if (persistedCapture is not null)
            {
                var identity = persistedCapture(process) ?? throw new InvalidOperationException("capture-registration-unavailable");
                RegisterCapture(process, identity);
            }
            return process;
        }
        catch
        {
            ForgetCapture(process);
            var closed = StopStartedProcess(process,onVerifiedClosed);
            process.Dispose();
            if (!closed) throw new ProcessOwnershipUncertainException();
            throw;
        }
    }

    private static bool StopStartedProcess(Process process,Action? onVerifiedClosed){try{process.Kill(true);var closed=process.WaitForExit(10_000);if(closed)onVerifiedClosed?.Invoke();return closed;}catch{return false;}}

    public void Dispose()
    {
        lock (ownershipGate)
        {
            if (disposed) return;
            disposed = true;
            captures.Clear();
            if (job != IntPtr.Zero) CloseHandle(job);
            foreach (var child in children)
            {
                try { child.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException) { }
                child.Dispose();
            }
            children.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct JOBOBJECT_BASIC_LIMIT_INFORMATION { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)] private struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)] private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION { public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

internal sealed class ProcessOwnershipUncertainException : Exception { public ProcessOwnershipUncertainException():base("worker-ownership-uncertain"){} }
