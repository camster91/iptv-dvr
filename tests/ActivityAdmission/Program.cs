using System.Diagnostics;
using System.Reflection;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dvr.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

internal static class Program
{
    private sealed record NamedResult(string Name, bool Passed, string? Failure);
    private sealed class CheckFailure(string code) : Exception(code);

    private static void Need(bool condition, string code)
    {
        if (!condition) throw new CheckFailure(code);
    }

    public static async Task<int> Main()
    {
        var results = new List<NamedResult>();
        // The behavioral regression runs first; coverage cannot mask its result.
        await Run("stale-begin-result-rejects-replacement-owner", StaleResult);
        await Run("capacity-128-immediate-refusal-idempotent-dispose", Capacity);
        await Run("intake-16-work-128-independent-budgets-both-drain", IntakeBudget);
        await Run("native-census-boundaries", NativeCensusBoundaries);
        await Run("native-begin-result-response-lifecycle", ResponseLifecycle);
        await Run("native-completion-cancellation-replacement-race-stress-32", ResponseCancellationRace);
        await Run("drain-waits-existing-scope-competing-begin-409", Drain);
        await Run("cancellation-reopens-own-fence", CancelOwn);
        await Run("cancelled-old-begin-final-entry-cleanup-overlaps-replacement", CancelOld);
        await Run("drain-timeout-finite-code-reopens", Timeout);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            passed = results.All(result => result.Passed),
            scope = "private-native-activity-admission",
            results,
            count = results.Count
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        return results.All(result => result.Passed) ? 0 : 1;

        async Task Run(string name, Func<Task> test)
        {
            try
            {
                RequireNativeMemory();
                await test();
                results.Add(new(name, true, null));
            }
            catch (CheckFailure error) { results.Add(new(name, false, error.Message)); }
            catch (ActivityRefusal) { results.Add(new(name, false, "unexpected-activity-refusal")); }
            catch (Exception) { results.Add(new(name, false, "native-harness-or-product-exception")); }
        }
    }

    private static Task StaleResult() => WithNativeStore(StaleResultCore);

    private static async Task WithNativeStore(Func<DvrStore, ServiceProvider, Task> test)
    {
        var savedState = Environment.GetEnvironmentVariable("DVR_STATE_ROOT");
        var savedMedia = Environment.GetEnvironmentVariable("DVR_MEDIA_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "dvr-activity-admission-" + Guid.NewGuid().ToString("N"));
        DvrStore? store = null;
        ServiceProvider? services = null;
        try
        {
            Environment.SetEnvironmentVariable("DVR_STATE_ROOT", null);
            Environment.SetEnvironmentVariable("DVR_MEDIA_ROOT", null);
            // No environment provider and no fake DPAPI/ACL switches.
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Dvr:StateRoot"] = Path.Combine(root, "state"),
                    ["Dvr:MediaRoot"] = Path.Combine(root, "media")
                }).Build();
            var registrations = new ServiceCollection();
            registrations.AddSingleton<IConfiguration>(configuration);
            registrations.AddLogging();
            registrations.AddOptions();
            registrations.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
            services = registrations.BuildServiceProvider();
            store = ActivatorUtilities.CreateInstance<DvrStore>(services);
            Need(Path.GetFullPath(store.MediaRoot).Equals(
                Path.GetFullPath(Path.Combine(root, "media")), StringComparison.OrdinalIgnoreCase),
                "native-store-private-media-root-required");
            await test(store, services);
        }
        finally
        {
            try
            {
                store?.Dispose();
                services?.Dispose();
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                Need(!Directory.Exists(root), "native-owned-root-cleanup-failed");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DVR_STATE_ROOT", savedState);
                Environment.SetEnvironmentVariable("DVR_MEDIA_ROOT", savedMedia);
            }
        }
    }

    private static async Task StaleResultCore(DvrStore store, ServiceProvider services)
    {
            var old = await store.Activity.BeginAsync(1000, 30000, CancellationToken.None);
            Need(store.Activity.Release(old.Id), "old-hold-release-failed");
            var replacement = await store.Activity.BeginAsync(1000, 30000, CancellationToken.None);
            Need(replacement.Id != old.Id, "replacement-owner-not-distinct");
            try
            {
                using var body = new MemoryStream();
                var context = new DefaultHttpContext { RequestServices = services };
                context.Response.Body = body;
                await new ActivityBeginResult(store, old).ExecuteAsync(context);
                // Check ownership even on the old implementation's successful write.
                Need(store.Activity.Snapshot().Phase == "held",
                    "stale-result-cleared-replacement-hold");
                Need(!store.Activity.Release(old.Id), "stale-id-released-replacement");
                Need(store.Activity.Snapshot().Phase == "held",
                    "stale-release-cleared-replacement");
                Need(context.Response.StatusCode == StatusCodes.Status404NotFound,
                    "stale-result-must-refuse-404-owner-mismatch");
                body.Position = 0;
                using var response = await JsonDocument.ParseAsync(body);
                var refusal = response.RootElement;
                Need(refusal.ValueKind == JsonValueKind.Object,
                    "stale-result-refusal-must-be-json-object");
                Need(refusal.EnumerateObject().Count() == 1
                    && refusal.TryGetProperty("code", out var code)
                    && code.ValueKind == JsonValueKind.String
                    && code.GetString() == "activity-quiescence-not-found",
                    "stale-result-refusal-must-contain-only-exact-code");
            }
            finally
            {
                Need(store.Activity.Release(replacement.Id),
                    "replacement-id-no-longer-owns-hold");
            }
    }

    private static Task Capacity()
    {
        var gate = new ActivityAdmission();
        var entries = new List<IDisposable>();
        try
        {
            for (var index = 0; index < 128; index++)
            {
                var entry = gate.TryEnter(out var refusal);
                Need(entry is not null && refusal is null, "capacity-premature-refusal");
                entries.Add(entry!);
            }
            var clock = Stopwatch.StartNew();
            var excess = gate.TryEnter(out var capacity);
            Need(excess is null && capacity is
                { Status: 503, Code: "activity-capacity-exceeded" },
                "capacity-129-not-refused");
            Need(clock.Elapsed < TimeSpan.FromSeconds(1), "capacity-refusal-not-immediate");
            Need(gate.Snapshot() == new ActivityGateSnapshot("open", 128),
                "capacity-refusal-changed-count");
            entries[0].Dispose();
            entries[0].Dispose();
            Need(gate.Snapshot().ActiveOperations == 127, "dispose-not-idempotent");
            using var replacement = gate.TryEnter(out var reopened);
            Need(replacement is not null && reopened is null
                && gate.Snapshot().ActiveOperations == 128,
                "capacity-slot-not-reusable");
        }
        finally { foreach (var entry in entries) entry.Dispose(); }
        Need(gate.Snapshot() == new ActivityGateSnapshot("open", 0),
            "capacity-cleanup-count-invalid");
        return Task.CompletedTask;
    }

    private static async Task IntakeBudget()
    {
        var gate = new ActivityAdmission();
        var entries = new List<IDisposable>();
        using var cancellation = new CancellationTokenSource();
        Task<ActivityHold>? pending = null;
        ActivityHold? hold = null;
        try
        {
            for (var i = 0; i < 144; i++)
            {
                ActivityRefusal? refusal;
                var entry = i < 16 ? gate.TryEnterIntake(out refusal) : gate.TryEnter(out refusal);
                Need(entry is not null && refusal is null, "independent-budget-premature-refusal");
                entries.Add(entry!);
            }
            var clock = Stopwatch.StartNew();
            using var intake = gate.TryEnterIntake(out var intakeRefusal);
            using var work = gate.TryEnter(out var workRefusal);
            Need(intake is null && work is null && intakeRefusal is { Status: 503, Code: "activity-capacity-exceeded" }
                && workRefusal is { Status: 503, Code: "activity-capacity-exceeded" }
                && clock.Elapsed < TimeSpan.FromSeconds(1), "independent-budget-excess-not-finitely-refused");
            Need(gate.Snapshot() == new ActivityGateSnapshot("open", 144), "independent-budget-total-invalid");
            pending = gate.BeginAsync(5000, 30000, cancellation.Token);
            Need(!pending.IsCompleted && gate.Snapshot() == new ActivityGateSnapshot("draining", 144), "both-budgets-not-counted-draining");
            foreach (var entry in entries.Skip(16)) { entry.Dispose(); entry.Dispose(); }
            Need(!pending.IsCompleted && gate.Snapshot() == new ActivityGateSnapshot("draining", 16), "intake-not-counted-draining");
            foreach (var entry in entries.Take(16)) { entry.Dispose(); entry.Dispose(); }
            hold = await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Need(gate.Snapshot() == new ActivityGateSnapshot("held", 0), "independent-budget-drain-incomplete");
        }
        finally
        {
            cancellation.Cancel();
            foreach (var entry in entries) { entry.Dispose(); entry.Dispose(); }
            if (pending is not null) try { hold = await pending.WaitAsync(TimeSpan.FromSeconds(3)); } catch (OperationCanceledException) { }
            if (hold is not null) gate.Release(hold.Id);
        }
        Need(gate.Snapshot() == new ActivityGateSnapshot("open", 0), "independent-budget-cleanup-invalid");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeTrace(uint mask, IntPtr context, IntPtr statement, IntPtr sql);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_trace_v2(IntPtr db, uint mask, IntPtr callback, IntPtr context);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_sql(IntPtr statement);

    private static Task NativeCensusBoundaries() => WithNativeStore(async (store, services) =>
    {
        var handle = store.Db.GetType().GetField("db", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(store.Db);
        Need(handle is IntPtr pointer && pointer != IntPtr.Zero, "census-native-db-handle-required");
        var db = (IntPtr)handle!;
        foreach (var boundary in new[] { "pre", "inside" })
        foreach (var change in new[] { "release", "expiry" })
        {
            var name = "census-" + boundary + "-" + change;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            using var body = new MemoryStream();
            var matched = 0;
            var callbackFailure = 0;
            NativeTrace trace = (mask, _, statement, sql) =>
            {
                try
                {
                    if (mask != 1) return 0;
                    var text = Marshal.PtrToStringUTF8(sql != IntPtr.Zero ? sql : sqlite3_sql(statement));
                    var matches = boundary == "pre"
                        ? string.Equals(text, "BEGIN IMMEDIATE", StringComparison.Ordinal)
                        : text?.StartsWith("SELECT COUNT(*) FROM playback_leases", StringComparison.Ordinal) == true;
                    if (!matches || Interlocked.CompareExchange(ref matched, 1, 0) != 0) return 0;
                    entered.TrySetResult(true);
                    if (!release.Wait(TimeSpan.FromSeconds(5)))
                        Interlocked.Exchange(ref callbackFailure, 1);
                }
                catch
                {
                    Interlocked.Exchange(ref callbackFailure, 2);
                    entered.TrySetResult(true);
                }
                return 0;
            };
            var old = await store.Activity.BeginAsync(1000, change == "expiry" ? 250 : 30000, CancellationToken.None);
            ActivityHold? replacement = null;
            Task? pending = null;
            var registered = false;
            var context = new DefaultHttpContext { RequestServices = services };
            context.Response.Body = body;
            try
            {
                Need(sqlite3_trace_v2(db, 1, Marshal.GetFunctionPointerForDelegate(trace), IntPtr.Zero) == 0,
                    name + "-trace-registration-failed");
                registered = true;
                var result = new ActivityBeginResult(store, old);
                // ExecuteAsync performs synchronous native SQL before returning its task.
                pending = Task.Run(() => result.ExecuteAsync(context));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Need(Volatile.Read(ref matched) == 1 && Volatile.Read(ref callbackFailure) == 0
                    && !pending.IsCompleted, name + "-native-statement-barrier-invalid");
                // Only the admission gate is touched while the native connection is blocked.
                if (change == "release")
                    Need(store.Activity.Release(old.Id), name + "-old-release-failed");
                else
                {
                    var delay = old.ExpiresAtUtc.AddMilliseconds(50) - DateTimeOffset.UtcNow;
                    Need(delay <= TimeSpan.FromSeconds(2), name + "-expiry-delay-invalid");
                    if (delay > TimeSpan.Zero) await Task.Delay(delay);
                    Need(store.Activity.Snapshot() == new ActivityGateSnapshot("open", 0),
                        name + "-monotonic-expiry-not-open");
                }
                replacement = await store.Activity.BeginAsync(1000, 30000, CancellationToken.None);
                Need(replacement.Id != old.Id && store.Activity.IsHeldBy(replacement.Id)
                    && !pending.IsCompleted && Volatile.Read(ref callbackFailure) == 0,
                    name + "-replacement-not-established-at-barrier");
                release.Set();
                await pending.WaitAsync(TimeSpan.FromSeconds(3));
                Need(Volatile.Read(ref callbackFailure) == 0, name + "-native-callback-failed");
                Need(!store.Activity.Release(old.Id) && store.Activity.IsHeldBy(replacement.Id)
                    && store.Activity.Snapshot() == new ActivityGateSnapshot("held", 0),
                    name + "-replacement-cleared");
                Need(context.Response.StatusCode == StatusCodes.Status404NotFound,
                    name + "-must-refuse-404");
                using var response = JsonDocument.Parse(body.ToArray());
                var json = response.RootElement;
                Need(json.ValueKind == JsonValueKind.Object && json.EnumerateObject().Count() == 1
                    && json.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                    && code.GetString() == "activity-quiescence-not-found",
                    name + "-refusal-must-contain-only-exact-code");
            }
            finally
            {
                release.Set();
                try
                {
                    // Drain before unregistering or allowing the delegate/store to be disposed.
                    if (pending is not null) await pending;
                }
                finally
                {
                    try
                    {
                        if (registered)
                            Need(sqlite3_trace_v2(db, 0, IntPtr.Zero, IntPtr.Zero) == 0,
                                name + "-trace-unregistration-failed");
                    }
                    finally
                    {
                        GC.KeepAlive(trace);
                        store.Activity.Release(old.Id);
                        if (replacement is not null)
                            Need(store.Activity.Release(replacement.Id), name + "-replacement-owner-lost");
                    }
                }
            }
            Need(store.Activity.Snapshot() == new ActivityGateSnapshot("open", 0), name + "-cleanup-invalid");
        }
    });

    private static Task ResponseLifecycle() => WithNativeStore(async (store, services) =>
    {
        foreach (var name in new[] { "json-write-failure", "complete-failure", "complete-barrier-replacement", "complete-barrier-cancel-replacement", "actual-write-barrier-failure-replacement", "actual-write-expiry-replacement-success", "completed-receipt-later-abort" })
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellation = new CancellationTokenSource();
            var expiryReplacement = name == "actual-write-expiry-replacement-success";
            var old = await store.Activity.BeginAsync(1000, expiryReplacement ? 150 : 30000, CancellationToken.None);
            ActivityHold? replacement = null;
            Task? pending = null;
            async Task Hook()
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (name is "json-write-failure" or "complete-failure" or "actual-write-barrier-failure-replacement") throw new IOException("response-fixture-write-failure");
            }
            using var body = new ResponseStream(name is "json-write-failure" or "actual-write-barrier-failure-replacement" or "actual-write-expiry-replacement-success" ? Hook : () => Task.CompletedTask);
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = cancellation.Token };
            context.Features.Set<IHttpResponseBodyFeature>(new ResponseFeature(body,
                name is "json-write-failure" or "actual-write-barrier-failure-replacement" or "actual-write-expiry-replacement-success" ? () => Task.CompletedTask : Hook));
            try
            {
                pending = new ActivityBeginResult(store, old).ExecuteAsync(context);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Need(!pending.IsCompleted && store.Activity.IsHeldBy(old.Id), name + "-barrier-not-pending-with-old-owner");
                if (name.Contains("replacement", StringComparison.Ordinal))
                {
                    if (expiryReplacement)
                    {
                        var delay = old.ExpiresAtUtc.AddMilliseconds(50) - DateTimeOffset.UtcNow;
                        Need(delay <= TimeSpan.FromSeconds(2), name + "-expiry-delay-invalid");
                        if (delay > TimeSpan.Zero) await Task.Delay(delay);
                        Need(store.Activity.Snapshot() == new ActivityGateSnapshot("open", 0),
                            name + "-monotonic-expiry-not-open");
                    }
                    else
                        Need(store.Activity.Release(old.Id), name + "-old-release-failed");
                    replacement = await store.Activity.BeginAsync(1000, 30000, CancellationToken.None);
                    Need(replacement.Id != old.Id && !pending.IsCompleted,
                        name + "-replacement-barrier-invalid");
                }
                if (name == "complete-barrier-cancel-replacement") cancellation.Cancel();
                release.TrySetResult(true);
                Exception? failure = null;
                try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (Exception error) when (error is IOException or OperationCanceledException) { failure = error; }
                var writeFailure = name is "json-write-failure" or "complete-failure" or "actual-write-barrier-failure-replacement";
                Need(writeFailure ? failure is IOException : name == "complete-barrier-cancel-replacement" ? failure is OperationCanceledException : failure is null,
                    name + "-unexpected-result");
                if (replacement is not null)
                {
                    Need(!store.Activity.Release(old.Id) && store.Activity.IsHeldBy(replacement.Id), name + "-replacement-cleared");
                    if (expiryReplacement)
                    {
                        using var receipt = JsonDocument.Parse(body.ToArray());
                        var json = receipt.RootElement;
                        // A successful receipt remains a snapshot, never current terminal authority.
                        Need(context.Response.StatusCode == 200 && json.GetProperty("id").GetGuid() == old.Id
                            && json.GetProperty("id").GetGuid() != replacement.Id
                            && json.GetProperty("quiescenceState").GetString() == "held"
                            && json.GetProperty("activeOperations").GetInt32() == 0
                            && json.GetProperty("canStop").ValueKind == JsonValueKind.False,
                            name + "-receipt-invalid");
                        cancellation.Cancel();
                        Need(store.Activity.IsHeldBy(replacement.Id), name + "-old-cleanup-cleared-replacement");
                    }
                }
                else if (writeFailure)
                    Need(store.Activity.Snapshot() == new ActivityGateSnapshot("open", 0), name + "-old-hold-leaked");
                else
                {
                    using var receipt = JsonDocument.Parse(body.ToArray());
                    var json = receipt.RootElement;
                    Need(context.Response.StatusCode == 200 && json.GetProperty("id").GetGuid() == old.Id
                        && json.GetProperty("quiescenceState").GetString() == "held"
                        && json.GetProperty("activeOperations").GetInt32() == 0
                        && json.GetProperty("canStop").ValueKind == JsonValueKind.False,
                        name + "-receipt-invalid");
                    cancellation.Cancel();
                    Need(store.Activity.IsHeldBy(old.Id), name + "-later-abort-cleared-successful-hold");
                    Need(store.Activity.Release(old.Id), name + "-exact-release-failed");
                }
            }
            finally
            {
                release.TrySetResult(true);
                cancellation.Cancel();
                try
                {
                    if (pending is not null) try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception error) when (error is IOException or OperationCanceledException) { }
                }
                finally
                {
                    store.Activity.Release(old.Id);
                    if (replacement is not null) store.Activity.Release(replacement.Id);
                }
            }
            Need(store.Activity.Snapshot() == new ActivityGateSnapshot("open", 0), name + "-cleanup-invalid");
        }
    });

    private static Task ResponseCancellationRace() => WithNativeStore(async (store, services) =>
    {
        for (var iteration = 0; iteration < 32; iteration++)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var race = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellationRelease = new ManualResetEventSlim();
            using var cancellation = new CancellationTokenSource();
            // Registered before ExecuteAsync: the result's later callback runs first (LIFO).
            using var earlierRegistration = cancellation.Token.Register(() =>
            {
                cancellationEntered.TrySetResult(true);
                if (!cancellationRelease.Wait(TimeSpan.FromSeconds(3)))
                    throw new CheckFailure("race-cancellation-callback-release-deadline");
            });
            var old = await store.Activity.BeginAsync(1000, 30000, CancellationToken.None);
            ActivityHold? replacement = null;
            Task? pending = null;
            Task? cancelTask = null;
            Task? completeTask = null;
            using var body = new MemoryStream();
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = cancellation.Token };
            context.Features.Set<IHttpResponseBodyFeature>(new ResponseFeature(body, async () =>
            {
                entered.TrySetResult(true);
                await complete.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }));
            try
            {
                pending = new ActivityBeginResult(store, old).ExecuteAsync(context);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Need(!pending.IsCompleted && store.Activity.IsHeldBy(old.Id), "race-completion-barrier-invalid");
                Need(store.Activity.Release(old.Id), "race-old-release-failed");
                replacement = await store.Activity.BeginAsync(1000, 30000, CancellationToken.None);
                cancelTask = Task.Run(async () => { await race.Task; cancellation.Cancel(); });
                completeTask = Task.Run(async () => { await race.Task; complete.TrySetResult(true); });
                race.TrySetResult(true);
                await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await completeTask.WaitAsync(TimeSpan.FromSeconds(3));
                // Do not await result disposal while the earlier cancellation callback is blocked.
                cancellationRelease.Set();
                await cancelTask.WaitAsync(TimeSpan.FromSeconds(3));
                try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (OperationCanceledException) { }
                Need(!store.Activity.Release(old.Id) && store.Activity.IsHeldBy(replacement.Id)
                    && store.Activity.Snapshot() == new ActivityGateSnapshot("held", 0),
                    "race-old-cleanup-cleared-replacement");
            }
            finally
            {
                race.TrySetResult(true);
                complete.TrySetResult(true);
                cancellationRelease.Set();
                try
                {
                    if (cancelTask is not null) await cancelTask.WaitAsync(TimeSpan.FromSeconds(3));
                    if (completeTask is not null) await completeTask.WaitAsync(TimeSpan.FromSeconds(3));
                    if (pending is not null)
                        try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
                        catch (OperationCanceledException) { }
                }
                finally
                {
                    store.Activity.Release(old.Id);
                    if (replacement is not null)
                        Need(store.Activity.Release(replacement.Id), "race-replacement-owner-lost");
                }
            }
            Need(store.Activity.Snapshot() == new ActivityGateSnapshot("open", 0), "race-cleanup-invalid");
        }
    });

    private sealed class ResponseStream(Func<Task> beforeWrite) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await beforeWrite();
            await base.WriteAsync(buffer, cancellationToken);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class ResponseFeature(Stream stream, Func<Task> complete) : IHttpResponseBodyFeature
    {
        public Stream Stream => stream;
        public PipeWriter Writer { get; } = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CompleteAsync() => complete();
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static async Task Drain()
    {
        var gate = new ActivityAdmission();
        using var entry = Enter(gate);
        var pending = gate.BeginAsync(2000, 30000, CancellationToken.None);
        Need(!pending.IsCompleted && gate.Snapshot() == new ActivityGateSnapshot("draining", 1),
            "drain-did-not-wait-for-existing-scope");
        try
        {
            await Refusal(() => gate.BeginAsync(1000, 1000, CancellationToken.None),
                409, "activity-quiescence-conflict");
            using var refused = gate.TryEnter(out var reason);
            Need(refused is null && reason is { Status: 503, Code: "activity-quiescing" },
                "drain-admitted-new-scope");
        }
        finally { entry.Dispose(); }
        var hold = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            Need(gate.Snapshot() == new ActivityGateSnapshot("held", 0),
                "drain-did-not-hold-after-existing-scope-ended");
        }
        finally { Need(gate.Release(hold.Id), "drain-owner-release-failed"); }
    }

    private static async Task CancelOwn()
    {
        var gate = new ActivityAdmission();
        using var entry = Enter(gate);
        using var cancellation = new CancellationTokenSource();
        var pending = gate.BeginAsync(2000, 30000, cancellation.Token);
        Need(!pending.IsCompleted && gate.Snapshot().Phase == "draining",
            "cancel-own-not-draining");
        cancellation.Cancel();
        await Cancelled(pending);
        Need(gate.Snapshot() == new ActivityGateSnapshot("open", 1),
            "cancel-own-did-not-reopen");
        using var another = Enter(gate);
    }

    private static async Task CancelOld()
    {
        var gate = new ActivityAdmission();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var monitor = typeof(ActivityAdmission).GetField("gate", flags)?.GetValue(gate);
        var ownerField = typeof(ActivityAdmission).GetField("owner", flags);
        Need(monitor is not null && ownerField is not null, "overlap-existing-gate-owner-fields-required");
        using var entry = Enter(gate);
        using var cancellation = new CancellationTokenSource();
        var pending = gate.BeginAsync(5000, 30000, cancellation.Token);
        ActivityHold? replacement = null;
        Task? cancelTask = null;
        Guid oldId = Guid.Empty;
        try
        {
            lock (monitor!)
            {
                Need(!pending.IsCompleted && gate.Snapshot() == new ActivityGateSnapshot("draining", 1),
                    "overlap-old-begin-not-draining");
                // Read ownership from this real pending begin; never manufacture an owner.
                var actualOwner = ownerField!.GetValue(gate);
                Need(actualOwner is Guid id && id != Guid.Empty, "overlap-real-pending-owner-required");
                oldId = (Guid)actualOwner!;
                cancelTask = Task.Run(() => cancellation.Cancel());
                Need(SpinWait.SpinUntil(() => cancellation.IsCancellationRequested, TimeSpan.FromSeconds(3)),
                    "overlap-cancellation-not-requested");
                // Cleanup on another thread cannot enter this monitor until replacement exists.
                entry.Dispose();
                Need(gate.Release(oldId), "overlap-exact-pending-owner-release-failed");
                var next = gate.BeginAsync(1000, 30000, CancellationToken.None);
                Need(next.IsCompletedSuccessfully, "overlap-zero-active-replacement-not-synchronous");
                replacement = next.GetAwaiter().GetResult();
                Need(replacement.Id != oldId && gate.IsHeldBy(replacement.Id)
                    && gate.Snapshot() == new ActivityGateSnapshot("held", 0),
                    "overlap-replacement-not-established-under-monitor");
            }
            await cancelTask.WaitAsync(TimeSpan.FromSeconds(3));
            var refused = false;
            try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (OperationCanceledException) { refused = true; }
            catch (ActivityRefusal) { refused = true; }
            Need(refused, "overlap-old-begin-not-cancelled-or-refused");
            Need(!gate.Release(oldId) && gate.IsHeldBy(replacement.Id)
                && gate.Snapshot() == new ActivityGateSnapshot("held", 0),
                "overlap-old-cleanup-cleared-replacement");
        }
        finally
        {
            entry.Dispose();
            cancellation.Cancel();
            if (cancelTask is not null) await cancelTask.WaitAsync(TimeSpan.FromSeconds(3));
            try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (OperationCanceledException) { }
            catch (ActivityRefusal) { }
            finally
            {
                if (replacement is not null)
                    Need(gate.Release(replacement.Id), "overlap-replacement-owner-lost");
                else if (oldId != Guid.Empty) gate.Release(oldId);
            }
        }
        Need(gate.Snapshot() == new ActivityGateSnapshot("open", 0), "overlap-cleanup-invalid");
    }

    private static async Task Timeout()
    {
        var gate = new ActivityAdmission();
        using var entry = Enter(gate);
        var clock = Stopwatch.StartNew();
        var pending = gate.BeginAsync(100, 1000, CancellationToken.None);
        Need(!pending.IsCompleted && gate.Snapshot().Phase == "draining",
            "timeout-not-draining");
        await Refusal(() => pending, 503, "activity-drain-timeout");
        Need(clock.Elapsed < TimeSpan.FromSeconds(3)
            && gate.Snapshot() == new ActivityGateSnapshot("open", 1),
            "timeout-not-bounded-or-not-open");
        using var admitted = Enter(gate);
    }

    private static IDisposable Enter(ActivityAdmission gate)
    {
        var entry = gate.TryEnter(out var refusal);
        Need(entry is not null && refusal is null, "expected-scope-admission-failed");
        return entry!;
    }

    private static async Task Refusal(Func<Task<ActivityHold>> operation, int status, string code)
    {
        ActivityRefusal? actual = null;
        try { await operation().WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (ActivityRefusal error) { actual = error; }
        Need(actual is not null && actual.Status == status && actual.Code == code,
            "finite-refusal-status-or-code-invalid");
    }

    private static async Task Cancelled(Task<ActivityHold> pending)
    {
        var cancelled = false;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (OperationCanceledException) { cancelled = true; }
        Need(cancelled, "begin-cancellation-not-propagated");
    }

    private static void RequireNativeMemory()
    {
        Need(OperatingSystem.IsWindows(), "windows-native-required");
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        Need(GlobalMemoryStatusEx(ref memory), "native-memory-query-failed");
        Need(memory.AvailablePhysical > 3UL * 1024 * 1024 * 1024,
            "more-than-three-gib-free-memory-required");
        Need(!Enabled("DVR_TEST_FAKE_SECRET_STORE") && !Enabled("DVR_TEST_SKIP_ACL"),
            "native-acl-and-dpapi-required");
    }

    private static bool Enabled(string name) => string.Equals(
        Environment.GetEnvironmentVariable(name), "true", StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);
}
