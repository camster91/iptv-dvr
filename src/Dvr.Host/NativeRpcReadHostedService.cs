using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Dvr.Host;

// Loaded only when explicitly enabled. The native bridge name and location are
// fixed to the Host assembly directory; configuration cannot nominate a DLL.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class NativeRpcReadHostedService : IHostedService, IDisposable
{
    internal const string SystemSid = "S-1-5-18";
    private const string LibraryName = "dvr_rpc_read_bridge.dll";
    private readonly DvrStore store;
    private readonly StorageGate storage;
    private readonly IConfiguration configuration;
    private NativeRpcReadDispatcher? dispatcher;
    private IntPtr library;
    private StopDelegate? stop;
    private DispatchDelegate? callback;
    private bool started;
    private bool nativeMayOwnCallback;
    private static readonly ConcurrentBag<QuarantinedNativeState> Quarantined = new();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DispatchDelegate(uint operation, uint requestLength, IntPtr request,
        uint responseCapacity, IntPtr response, out uint responseLength);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint StartDelegate(
        [MarshalAs(UnmanagedType.LPWStr)] string callerSid,
        DispatchDelegate callback);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint StopDelegate();

    public NativeRpcReadHostedService(DvrStore store, StorageGate storage,
        IConfiguration configuration)
    {
        this.store = store;
        this.storage = storage;
        this.configuration = configuration;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var enrollment = ValidateEnrollment(configuration);

        var baseDirectory = Path.GetFullPath(AppContext.BaseDirectory);
        var path = Path.GetFullPath(Path.Combine(baseDirectory, LibraryName));
        if (!string.Equals(Path.GetDirectoryName(path), baseDirectory.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase) || !File.Exists(path)
            || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("native-rpc-library-unavailable");

        dispatcher = new NativeRpcReadDispatcher(store, storage, enrollment.Actor, configuration);
        try
        {
            library = NativeLibrary.Load(path, typeof(NativeRpcReadHostedService).Assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
            var start = Marshal.GetDelegateForFunctionPointer<StartDelegate>(
                NativeLibrary.GetExport(library, "DvrRpcServerStartSystem"));
            stop = Marshal.GetDelegateForFunctionPointer<StopDelegate>(
                NativeLibrary.GetExport(library, "DvrRpcServerStop"));
            callback = Dispatch;
            nativeMayOwnCallback = true;
            var status = start(enrollment.CallerSid, callback);
            if (status != 0) throw new InvalidOperationException("native-rpc-start-" + status);
            started = true;
            return Task.CompletedTask;
        }
        catch
        {
            if (nativeMayOwnCallback) Quarantine();
            else ReleaseManagedAndLibrary();
            throw;
        }
    }

    internal static NativeRpcReadEnrollment ValidateEnrollment(IConfiguration configuration)
    {
        var callerText = configuration["Dvr:NativeRpcReadClientSid"];
        SecurityIdentifier caller;
        try
        {
            caller = new SecurityIdentifier(callerText ?? string.Empty);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("native-rpc-caller-enrollment-invalid");
        }
        if (!string.Equals(caller.Value, callerText, StringComparison.Ordinal)
            || string.Equals(caller.Value, SystemSid, StringComparison.Ordinal))
            throw new InvalidOperationException("native-rpc-caller-enrollment-invalid");

        var actorId = configuration["Dvr:NativeRpcReadActorUserId"];
        var versionText = configuration["Dvr:NativeRpcReadActorAuthVersion"];
        if (!LocalMcpControlService.LiteralId(actorId)
            || !long.TryParse(versionText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var version) || version <= 0)
            throw new InvalidOperationException("native-rpc-actor-enrollment-invalid");
        return new NativeRpcReadEnrollment(caller.Value,
            new MachineControlActor(actorId!, version));
    }

    private uint Dispatch(uint operation, uint requestLength, IntPtr request,
        uint responseCapacity, IntPtr response, out uint responseLength)
    {
        responseLength = 0;
        try
        {
            if (dispatcher is null || requestLength > NativeRpcReadDispatcher.MaximumRequestBytes
                || responseCapacity != NativeRpcReadDispatcher.MaximumResponseBytes
                || request == IntPtr.Zero || response == IntPtr.Zero)
                return NativeRpcReadDispatcher.InvalidData;
            var input = new byte[requestLength];
            if (input.Length != 0) Marshal.Copy(request, input, 0, input.Length);
            var output = new byte[NativeRpcReadDispatcher.MaximumResponseBytes];
            var status = dispatcher.Dispatch(operation, input, output, out var written);
            if (written is < 0 or > NativeRpcReadDispatcher.MaximumResponseBytes)
                return NativeRpcReadDispatcher.InvalidData;
            if (written > 0) Marshal.Copy(output, 0, response, written);
            responseLength = (uint)written;
            return status;
        }
        catch (Exception)
        {
            responseLength = 0;
            try
            {
                if (response != IntPtr.Zero
                    && responseCapacity == NativeRpcReadDispatcher.MaximumResponseBytes)
                    Marshal.Copy(new byte[NativeRpcReadDispatcher.MaximumResponseBytes], 0,
                        response, NativeRpcReadDispatcher.MaximumResponseBytes);
            }
            catch (Exception) { }
            return NativeRpcReadDispatcher.InvalidData;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (started && stop is not null)
        {
            var status = stop();
            if (status != 0) throw new InvalidOperationException("native-rpc-stop-" + status);
            started = false;
            nativeMayOwnCallback = false;
            ReleaseManagedAndLibrary();
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (nativeMayOwnCallback && stop is not null)
        {
            uint status;
            try { status = stop(); }
            catch (Exception) { status = uint.MaxValue; }
            if (status != 0)
            {
                Quarantine();
                return;
            }
            nativeMayOwnCallback = false;
            started = false;
        }
        ReleaseManagedAndLibrary();
    }

    private void ReleaseManagedAndLibrary()
    {
        callback = null;
        stop = null;
        dispatcher?.Dispose();
        dispatcher = null;
        if (library != IntPtr.Zero)
        {
            NativeLibrary.Free(library);
            library = IntPtr.Zero;
        }
    }

    private void Quarantine()
    {
        if (library != IntPtr.Zero && callback is not null)
            Quarantined.Add(new QuarantinedNativeState(library, callback, stop));
        library = IntPtr.Zero;
        callback = null;
        stop = null;
    }

    private sealed record QuarantinedNativeState(IntPtr Library, DispatchDelegate Callback,
        StopDelegate? Stop);
}

internal sealed record NativeRpcReadEnrollment(string CallerSid, MachineControlActor Actor);
