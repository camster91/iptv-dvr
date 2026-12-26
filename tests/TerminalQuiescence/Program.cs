using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using Dvr.Host;
using System.Net;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

internal static class Program
{
    private const string Actor = "terminal-test-actor";
    private const string Owner = "terminal-test-owner";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    public static async Task<int> Main()
    {
        var cases = new (string Name, Func<Fixture, Task> Run)[]
        {
            ("identity-and-startup-refusals", IdentityAndStartup),
            ("unbound-browser-hold", Unbound),
            ("expired-hold-replacement", Expiry),
            ("canceled-consume", CanceledConsume),
            ("canceled-begin-and-final-entry", CanceledBegin),
            ("unknown-source-ownership", SourceOwnership),
            ("automatic-refresh-ownership", RefreshOwnership),
            ("orphan-media-index-ownership", OrphanMediaIndexOwnership),
            ("media-file-ownership", MediaFile),
            ("media-directory-ownership", MediaDirectory),
            ("unknown-native-supervisor", UnknownSupervisor),
            ("native-job-live-owned-child-refuses", LiveSupervisor),
            ("actual-hosted-recorder-startup", ActualRecorderStartup),
            ("durable-auth-revocation", Revocation),
            ("populated-future-booking-stop-and-native-reopen", PopulatedPositive),
            ("populated-published-media-positive", PublishedMediaPositive),
            ("populated-inactive-retained-media-configured-lifecycle", RetainedMediaLifecycle),
            ("populated-producer-drain-and-changed-census", PopulatedDrain),
            ("unit-readiness-real-host-terminal-stop", Positive)
        };
        var results = new List<object>();
        var failed = false;
        var acceptedMediaBaselines = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in cases.Concat(PopulatedNegativeCases()).Concat(MediaNegativeCases(acceptedMediaBaselines)))
        {
            Fixture? fixture = null;
            var error = "none";
            try
            {
                var actualRecorder = item.Name == "actual-hosted-recorder-startup";
                fixture = await Fixture.Create(actualRecorder: actualRecorder, start: !actualRecorder);
                await item.Run(fixture).WaitAsync(Deadline);
            }
            catch (Exception ex)
            {
                error = ex switch
                {
                    Prerequisite => "native-prerequisite-unavailable",
                    AssertionFailure assertion => "behavior-assertion-failed-line-" + assertion.Line,
                    ActivityRefusal => "unexpected-refusal",
                    OperationCanceledException => "unexpected-cancellation",
                    TimeoutException => "deadline-exceeded",
                    _ => "unexpected-runtime-failure"
                };
            }
            finally
            {
                if (fixture is not null)
                {
                    try { await fixture.Cleanup(); }
                    catch { error = "fixture-cleanup-failed"; }
                }
            }
            failed |= error != "none";
            if (error == "none") acceptedMediaBaselines.Add(item.Name);
            results.Add(new { name = item.Name, passed = error == "none", error });
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            scope = "private-Kestrel-production-service",
            readiness = "unit-seam-except-actual-recorder-startup-populated-reopen-and-retained-media-configured-lifecycle",
            packagedProgramCovered = false,
            passed = !failed,
            cases = results
        }));
        return failed ? 1 : 0;
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new AssertionFailure(line);
    }

    private static async Task RefusesAsync(Func<Task> action)
    {
        try { await action(); }
        catch (ActivityRefusal) { return; }
        throw new AssertionFailure();
    }

    private static void Refuses(Action action)
    {
        try { action(); }
        catch (ActivityRefusal) { return; }
        throw new AssertionFailure();
    }

    private static async Task Cancels(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { return; }
        catch (ActivityRefusal) { return; }
        throw new AssertionFailure();
    }

    private static Task<ActivityHold> Begin(Fixture f, int holdMs = 5000,
        CancellationToken ct = default) =>
        f.Terminal.BeginAsync(Actor, 1, Owner, 5000, holdMs, ct);

    private static void Consume(Fixture f, ActivityHold hold, CancellationToken ct = default) =>
        f.Terminal.Consume(Actor, 1, Owner, hold.Id, ct);

    private static async Task IdentityAndStartup(Fixture f)
    {
        await RefusesAsync(() => f.Terminal.BeginAsync("missing", 1, Owner, 5000, 5000, default));
        await RefusesAsync(() => f.Terminal.BeginAsync(Actor, 2, Owner, 5000, 5000, default));
        Check(f.Store.Activity.Snapshot().Phase == "open");
        var h = await Begin(f);
        Refuses(() => f.Terminal.Consume("missing", 1, Owner, h.Id, default));
        f.Preserved(h);
        Refuses(() => f.Terminal.Consume(Actor, 2, Owner, h.Id, default));
        f.Preserved(h);
        Refuses(() => f.Terminal.Consume(Actor, 1, "different-owner", h.Id, default));
        f.Preserved(h);
        Refuses(() => f.Terminal.Consume(Actor, 1, Owner, Guid.NewGuid(), default));
        f.Preserved(h);
        Refuses(() => Consume(f, h));
        f.Preserved(h);
    }

    private static async Task Unbound(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await f.Store.Activity.BeginAsync(5000, 5000, default);
        Refuses(() => Consume(f, h));
        f.Preserved(h);
        await RefusesAsync(() => Begin(f));
        f.Preserved(h);
    }

    private static async Task Elapse(ActivityHold h)
    {
        var remaining = h.ExpiresAtUtc - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(50);
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
    }

    private static async Task Expiry(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var old = await Begin(f, 80);
        await Elapse(old);
        var replacement = await Begin(f);
        Check(old.Id != replacement.Id);
        Refuses(() => Consume(f, old));
        f.Preserved(replacement);
    }

    private static async Task CanceledConsume(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        using var ct = new CancellationTokenSource();
        ct.Cancel();
        await Cancels(() => { Consume(f, h, ct.Token); return Task.CompletedTask; });
        f.Preserved(h);
    }

    private static async Task CanceledBegin(Fixture f)
    {
        using var ct = new CancellationTokenSource();
        ct.Cancel();
        await Cancels(() => Begin(f, ct: ct.Token));
        Check(f.Store.Activity.Snapshot().Phase == "open");
        using var overlap = new CancellationTokenSource();
        var entry = f.Store.Activity.TryEnter(out var refusal);
        Check(entry is not null && refusal is null);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var draining = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exit = Task.Run(async () => { await release.Task; entry!.Dispose(); });
        var pending = Begin(f, ct: overlap.Token);
        var observer = Task.Run(async () =>
        {
            while (f.Store.Activity.Snapshot().Phase != "draining")
            {
                if (pending.IsCompleted) throw new AssertionFailure();
                await Task.Yield();
            }
            draining.TrySetResult(true);
        });
        try
        {
            await Task.WhenAny(draining.Task, observer).WaitAsync(Deadline);
            await observer;
            await draining.Task.WaitAsync(Deadline);
            overlap.Cancel();
        }
        finally { overlap.Cancel(); release.TrySetResult(true); await exit; }
        await Cancels(() => pending);
        Check(f.Store.Activity.Snapshot() is { Phase: "open", ActiveOperations: 0 });
        Check(!f.Lifetime.ApplicationStopping.IsCancellationRequested);
        using var admitted = f.Store.Activity.TryEnterIntake(out var after);
        Check(admitted is not null && after is null);
    }

    private static async Task SourceOwnership(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        f.Store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref) VALUES(?,?,?,?,?)",
            "owned-orphan-channel", "unknown-source", "fixture", "fixture", "fixture-stream-label");
        var before = BusinessSnapshot(f);
        Refuses(() => Consume(f, h));
        f.Preserved(h);
        Check(BusinessSnapshot(f) == before);
    }

    private static async Task RefreshOwnership(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        f.Store.Db.Execute("UPDATE automatic_guide_refresh_run SET source_id=? WHERE id=1", "owned-synthetic-source");
        Refuses(() => Consume(f, h));
        f.Preserved(h);
    }

    private static async Task OrphanMediaIndexOwnership(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        f.Store.Db.Execute("""
            INSERT INTO recording_segments
                (id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length)
            VALUES ('owned-orphan-segment','owned-orphan-recording',0,0,'owned-orphan.ts',1,0,1)
            """);
        Refuses(() => Consume(f, h));
        f.Preserved(h);
    }

    private static async Task MediaFile(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        File.WriteAllText(Path.Combine(f.Store.MediaRoot, "owned-synthetic.txt"), "fixture");
        Refuses(() => Consume(f, h));
        f.Preserved(h);
    }

    private static async Task MediaDirectory(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        Directory.CreateDirectory(Path.Combine(f.Store.MediaRoot, "owned-synthetic-directory"));
        Refuses(() => Consume(f, h));
        f.Preserved(h);
    }

    private static async Task UnknownSupervisor(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        f.Supervisor.Dispose();
        Refuses(() => Consume(f, h));
        f.Preserved(h);
    }

    private static async Task LiveSupervisor(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(executable)) throw new Prerequisite();
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 4" })
            psi.ArgumentList.Add(argument);
        using var child = f.Supervisor.Start(psi, "terminal-test");
        try
        {
            Check(!child.HasExited && !f.Supervisor.IsEmpty);
            Refuses(() => Consume(f, h));
            f.Preserved(h);
            Check(!child.HasExited && !f.Supervisor.IsEmpty);
        }
        finally
        {
            // Await this exact finite child naturally; no process census or kill.
            await child.WaitForExitAsync().WaitAsync(Deadline);
        }
        var clock = Stopwatch.StartNew();
        while (!f.Supervisor.IsEmpty && clock.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Yield();
        Check(child.HasExited && child.ExitCode == 0 && f.Supervisor.IsEmpty);
    }

    private static async Task ActualRecorderStartup(Fixture f)
    {
        Check(!f.Lifetime.ApplicationStarted.IsCancellationRequested);
        var storage = f.Host.Services.GetRequiredService<StorageGate>();
        Check(storage.ConfigurationIssue() == "storage-policy-not-configured");
        Check(!Directory.EnumerateFileSystemEntries(f.Store.MediaRoot).Any());
        Check(f.Supervisor.IsEmpty);
        var before = await Begin(f);
        Refuses(() => Consume(f, before));
        f.Preserved(before);

        // The real recorder cannot acquire its startup admission while this hold exists.
        await f.Host.StartAsync().WaitAsync(Deadline);
        Check(f.Lifetime.ApplicationStarted.IsCancellationRequested);
        Refuses(() => Consume(f, before));
        f.Preserved(before);
        Check(f.Store.Activity.Release(before.Id));

        var shutdown = f.Host.WaitForShutdownAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!f.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var h = await Begin(f, ct: deadline.Token);
            try { Consume(f, h, deadline.Token); }
            catch (ActivityRefusal)
            {
                Check(!f.Lifetime.ApplicationStopping.IsCancellationRequested);
                Check(f.Store.Activity.Release(h.Id));
                await Task.Yield();
            }
        }
        await shutdown.WaitAsync(Deadline);
        Check(f.Lifetime.ApplicationStopped.IsCancellationRequested);
        Check(f.Store.Activity.Snapshot() is { Phase: "terminal", ActiveOperations: 0 });
        Check(storage.ConfigurationIssue() == "storage-policy-not-configured");
        Check(!Directory.EnumerateFileSystemEntries(f.Store.MediaRoot).Any());
        Check(f.Supervisor.IsEmpty);
    }

    private static async Task Revocation(Fixture f)
    {
        f.Terminal.MarkStartupComplete();
        var h = await Begin(f);
        f.Store.Db.Execute("UPDATE users SET auth_version=2 WHERE id=?", Actor);
        Refuses(() => Consume(f, h));
        f.Preserved(h);
        Refuses(() => f.Terminal.Consume(Actor, 2, Owner, h.Id, default));
        f.Preserved(h);
    }

    private static ScheduleResult SeedPopulated(Fixture f, string? streamUrl = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var start = checked(now + (long)TimeSpan.FromDays(7).TotalMilliseconds);
        var stream = f.Store.Secrets.Put("terminal-fixture-stream", streamUrl ?? f.StartStreamSentinel());
        f.Store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES(?,?,0)",
            "owned-source", "inactive fixture provider");
        f.Store.Db.Execute("INSERT INTO channels(id,source_id,source_key,name,stream_ref,enabled,catalog_state) VALUES(?,?,?,?,?,1,'active')",
            "owned-channel", "owned-source", "fixture", "fixture channel", stream);
        f.Store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,identity,category,projection_state) VALUES(?,?,?,?,?,'unverified','Other','current')",
            "owned-future-programme", "owned-channel", "future fixture", start, start + 60000);
        var booking = new SchedulingService(f.Store).ScheduleOnce("owned-future-programme", 0, 0, now);
        Check(booking.Created && booking.State == "scheduled");

        // Explicit terminal row fixtures, shaped like Finish's paired updates.
        // These are metadata-only histories; this does not qualify published media.
        foreach (var status in new[] { "complete", "failed" })
        {
            var job = "owned-history-job-" + status;
            var recording = "owned-history-recording-" + status;
            f.Store.Db.Execute("INSERT INTO jobs(id,channel_id,title,start_ms,end_ms,state,reason,recording_id,created_ms) VALUES(?,?,?,?,?,?,?,?,?)",
                job, "owned-channel", "history " + status, now - 120000, now - 60000,
                status, status == "failed" ? "no-playable-media" : null, recording, now - 180000);
            f.Store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,started_ms,finished_ms,capture_phase,has_media) VALUES(?,?,?,?,?,?,'finalizing',0)",
                recording, job, "history " + status, status, now - 120000, now - 60000);
        }
        AssertFutureBooking(f, booking);
        Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs") == 3);
        Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings") == 3);
        Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM recordings r JOIN jobs j ON j.id=r.job_id AND j.recording_id=r.id WHERE j.state IN ('complete','failed') AND r.status=j.state AND r.finished_ms IS NOT NULL AND r.capture_phase='finalizing'") == 2);
        Check(!Directory.EnumerateFileSystemEntries(f.Store.MediaRoot).Any());
        Check(f.Supervisor.IsEmpty);
        return booking;
    }

    private static void AssertFutureBooking(Fixture f, ScheduleResult booking, bool metadataOnly = true)
    {
        Check(f.Store.Db.Scalar<long>("""
            SELECT COUNT(*) FROM jobs j JOIN recordings r ON r.id=j.recording_id AND r.job_id=j.id
            WHERE j.id=? AND r.id=? AND j.programme_id='owned-future-programme'
              AND j.state='scheduled' AND j.start_ms>? AND j.end_ms>j.start_ms
              AND r.status='growing' AND r.capture_phase='scheduled'
              AND r.started_ms IS NULL AND r.finished_ms IS NULL
              AND r.has_media=0 AND r.published_path IS NULL AND r.deletion_state='none'
            """, booking.JobId, booking.RecordingId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) == 1);
        if (metadataOnly)
            Check(f.Store.Db.Scalar<long>("SELECT (SELECT COUNT(*) FROM recording_segments)+(SELECT COUNT(*) FROM recording_epochs)+(SELECT COUNT(*) FROM gaps)+(SELECT COUNT(*) FROM ingest_leases)+(SELECT COUNT(*) FROM finalization_outputs)") == 0);
    }

    private static string BusinessSnapshot(Fixture f)
    {
        // Include every user table, including empty lease tables, settings,
        // catalogue projections, auth rows, histories and database ciphertext.
        // Sort columns and serialized rows rather than relying on SQLite row order.
        return f.Store.Db.Transaction(() => JsonSerializer.Serialize(
            f.Store.Db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'")
                .Select(row => (string)row["name"]!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .Select(name => new
                {
                    table = name,
                    rows = f.Store.Db.Query("SELECT * FROM \"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")
                        .Select(row => JsonSerializer.Serialize(row
                            .OrderBy(column => column.Key, StringComparer.Ordinal)
                            .ToDictionary(column => column.Key, column => column.Value, StringComparer.Ordinal)))
                        .OrderBy(row => row, StringComparer.Ordinal).ToArray()
                }).ToArray()));
    }

    private static string DurableFileSnapshot(Fixture f)
    {
        // SQLite database/WAL/SHM and the exclusive host lock are native storage
        // machinery. Their business contents are covered by BusinessSnapshot.
        // Preserve all other files byte-for-byte, including DPAPI ciphertext,
        // plus directory membership (so empty media directories cannot disappear).
        return JsonSerializer.Serialize(Directory.EnumerateFileSystemEntries(f.Root, "*", SearchOption.AllDirectories)
            .Select(path => new { path, relative = Path.GetRelativePath(f.Root, path).Replace('\\', '/') })
            .Where(item => item.relative != "state/.host.lock"
                && item.relative != "state/dvr.sqlite3"
                && item.relative != "state/dvr.sqlite3-wal"
                && item.relative != "state/dvr.sqlite3-shm"
                && item.relative != "state/dvr.sqlite3-journal")
            .OrderBy(item => item.relative, StringComparer.Ordinal)
            .Select(item => new
            {
                path = item.relative,
                directory = Directory.Exists(item.path),
                bytes = Directory.Exists(item.path) ? null : Convert.ToBase64String(File.ReadAllBytes(item.path))
            }).ToArray());
    }

    private static Uri PrivateProbe(Fixture f)
    {
        var addresses = f.Host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        Check(addresses is not null);
        var listener = new Uri(addresses!.Addresses.Single());
        Check(listener.Scheme == "http" && listener.Host == "127.0.0.1" && listener.Port > 0);
        return new Uri(listener, "/owned-private-probe");
    }

    private static async Task AssertListenerStopped(Fixture f, Uri probe)
    {
        var stopped = false;
        try { await f.ProbeAsync(probe); }
        catch (HttpRequestException ex) when (ex.StatusCode is null) { stopped = true; }
        Check(stopped);
    }

    private static async Task PopulatedPositive(Fixture f)
    {
        var booking = SeedPopulated(f);
        var rows = BusinessSnapshot(f);
        var files = DurableFileSnapshot(f);
        var probe = PrivateProbe(f);
        var response = await f.ProbeAsync(probe);
        Check(response.Status == HttpStatusCode.OK && response.Body == "owned-private-probe");
        Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
        f.Terminal.MarkStartupComplete(); // Only this first host uses the unit seam.
        var hold = await Begin(f);
        var shutdown = f.Host.WaitForShutdownAsync();
        Consume(f, hold); // Intentional red tracer against RequireEmpty.
        Check(f.Store.Activity.Snapshot() is { Phase: "terminal", ActiveOperations: 0 });
        Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
        await shutdown.WaitAsync(Deadline);
        Check(f.Lifetime.ApplicationStopped.IsCancellationRequested);
        await AssertListenerStopped(f, probe);
        AssertFutureBooking(f, booking);
        Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);

        // Dispose the native DB, semaphore and lock before reacquiring the same root.
        await f.ReopenActualRecorder();
        Check(!f.Lifetime.ApplicationStarted.IsCancellationRequested);
        Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
        AssertFutureBooking(f, booking);
        Check(f.Host.Services.GetRequiredService<StorageGate>().ConfigurationIssue() == "storage-policy-not-configured");
        await f.Host.StartAsync().WaitAsync(Deadline);
        probe = PrivateProbe(f);
        response = await f.ProbeAsync(probe);
        Check(response.Status == HttpStatusCode.OK && response.Body == "owned-private-probe");
        shutdown = f.Host.WaitForShutdownAsync();
        using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!f.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            ready.Token.ThrowIfCancellationRequested();
            hold = await Begin(f, ct: ready.Token);
            try { Consume(f, hold, ready.Token); }
            catch (ActivityRefusal)
            {
                f.Preserved(hold);
                Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
                Check(f.Store.Activity.Release(hold.Id));
                await Task.Delay(20, ready.Token);
            }
        }
        await shutdown.WaitAsync(Deadline);
        Check(f.Lifetime.ApplicationStopped.IsCancellationRequested);
        Check(f.Store.Activity.Snapshot() is { Phase: "terminal", ActiveOperations: 0 });
        await AssertListenerStopped(f, probe);
        AssertFutureBooking(f, booking);
        Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
        Check(!Directory.EnumerateFileSystemEntries(f.Store.MediaRoot).Any());
        Check(f.Supervisor.IsEmpty);
    }

    private static void SeedInactiveLeaseHistory(Fixture f)
    {
        var finish = f.Store.Db.Scalar<long>("SELECT finished_ms FROM recordings WHERE id='owned-history-recording-complete'");
        f.Store.Db.Execute("""
            INSERT INTO ingest_leases
                (id,job_id,fence,state,acquired_ms,local_closed_ms,released_ms,
                 worker_state,worker_phase,worker_generation)
            VALUES ('owned-history-ingest','owned-history-job-complete',1,'released',?,?,?,
                    'exited','capture',1)
            """, finish - 59000, finish - 1000, finish);
        // This session label is historical provenance, not current authority.
        f.Store.Db.Execute("""
            INSERT INTO playback_leases(id,recording_id,session_id,expires_ms,ended_ms)
            VALUES ('owned-history-browser','owned-history-recording-complete',
                    'owned-historical-session-label',?,?)
            """, finish + 30000, finish + 10000);
        f.Store.Db.Execute("""
            INSERT INTO machine_playback_leases
                (id,recording_id,owner_id,actor_user_id,actor_auth_version,expires_ms,ended_ms)
            VALUES ('owned-history-machine','owned-history-recording-complete',?,?,1,?,?)
            """, Owner, Actor, finish + 30000, finish + 10000);
        Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state='released' AND worker_state='exited' AND acquired_ms<local_closed_ms AND local_closed_ms<=released_ms AND child_pid IS NULL AND child_started_ms IS NULL") == 1);
        Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM playback_leases WHERE ended_ms IS NOT NULL AND ended_ms<expires_ms") == 1);
        Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM machine_playback_leases WHERE ended_ms IS NOT NULL AND ended_ms<expires_ms AND actor_user_id=? AND actor_auth_version=1 AND owner_id=?", Actor, Owner) == 1);
        Check(f.Supervisor.IsEmpty);
    }

    private static Action SeedMedia(Fixture f, bool retainedHistory)
    {
        var streamUrl = f.StartStreamSentinel();
        var booking = SeedPopulated(f, streamUrl);
        SeedInactiveLeaseHistory(f);
        // Synthetic sentinel bytes qualify preservation only, never video decoding.
        var bytes = new byte[] { 0x54, 0x51, 0x00, 0xff, 0x31, 0x0d, 0x0a, 0x80 };
        const string relative = "history.ts";
        const string staging = ".working/owned-history-recording-complete/finalization/output.ts";
        var path = Path.Combine(f.Store.MediaRoot, relative);
        File.WriteAllBytes(path, bytes);
        var identity = OwnedFileDeletion.ReadFile(path);
        var rootIdentity = OwnedFileDeletion.ReadDirectory(f.Store.MediaRoot);
        var finish = f.Store.Db.Scalar<long>("SELECT finished_ms FROM recordings WHERE id='owned-history-recording-complete'");
        f.Store.Db.Transaction(() =>
        {
            f.Store.Db.Execute("""
                UPDATE recordings SET has_media=1,published_path=?,published_volume=?,published_file_id=?
                WHERE id='owned-history-recording-complete'
                """, relative, identity.Volume, identity.FileId);
            f.Store.Db.Execute("""
                INSERT INTO finalization_outputs
                    (recording_id,staging_relative_path,final_relative_path,state,
                     file_volume,file_id,byte_length,created_ms,updated_ms)
                VALUES ('owned-history-recording-complete',?,?,'published',?,?,?,?,?)
                """, staging, relative, identity.Volume, identity.FileId, bytes.LongLength, finish - 1000, finish);
            f.Store.Db.Execute("""
                UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=1073741824,
                    root_volume=?,root_file_id=?,retention_enabled=0 WHERE id=1
                """, rootIdentity.Volume, rootIdentity.FileId);
        });
        const string segmentRelative = ".working/owned-history-recording-complete/epoch-000000/seg-000000.ts";
        var segmentPath = Path.Combine(f.Store.MediaRoot, segmentRelative.Replace('/', Path.DirectorySeparatorChar));
        var segmentBytes = new byte[] { 0x47, 0x00, 0xff, 0x10, 0x54, 0x51, 0x80, 0x0a, 0x31 };
        FileIdentity? segmentIdentity = null;
        FileIdentity? epochIdentity = null;
        if (retainedHistory)
        {
            // Producer-shaped synthetic retention, not provider capture or playable video.
            // Create only the known segment ancestors; staging remains absent.
            Directory.CreateDirectory(Path.GetDirectoryName(segmentPath)!);
            File.WriteAllBytes(segmentPath, segmentBytes);
            segmentIdentity = OwnedFileDeletion.ReadFile(segmentPath);
            epochIdentity = OwnedFileDeletion.ReadDirectory(Path.GetDirectoryName(segmentPath)!);
            var started = f.Store.Db.Scalar<long>("SELECT started_ms FROM recordings WHERE id='owned-history-recording-complete'");
            f.Store.Db.Transaction(() =>
            {
                f.Store.Db.Execute("""
                    INSERT INTO recording_epochs
                        (recording_id,epoch,directory_name,started_ms,ended_ms,reason)
                    VALUES ('owned-history-recording-complete',0,'epoch-000000',?,?,'producer-start')
                    """, started, finish - 2000);
                f.Store.Db.Execute("""
                    INSERT INTO recording_segments
                        (id,recording_id,epoch,ordinal,relative_path,duration_seconds,
                         sealed_ms,byte_length,file_volume,file_id)
                    VALUES ('owned-history-segment','owned-history-recording-complete',0,0,?,4.0,?,?,?,?)
                    """, segmentRelative, started + 4000, segmentBytes.LongLength,
                    segmentIdentity.Volume, segmentIdentity.FileId);
                f.Store.Db.Execute("""
                    INSERT INTO gaps(id,recording_id,start_ms,end_ms,precision,cause)
                    VALUES ('owned-history-gap','owned-history-recording-complete',?,?,'estimated','synthetic-history')
                    """, started + 10000, started + 11000);
                // Gap metadata implies uncertain coverage and a partial outcome.
                f.Store.Db.Execute("UPDATE jobs SET state='partial' WHERE id='owned-history-job-complete'");
                f.Store.Db.Execute("""
                    UPDATE recordings SET status='partial',gap_count=1,coverage_uncertain=1
                    WHERE id='owned-history-recording-complete'
                    """);
            });
            Check(f.Store.Db.Scalar<long>("""
                SELECT COUNT(*) FROM recording_segments s
                JOIN recording_epochs e ON e.recording_id=s.recording_id AND e.epoch=s.epoch
                JOIN recordings r ON r.id=s.recording_id
                WHERE s.id='owned-history-segment' AND s.epoch=0 AND s.ordinal=0
                  AND s.relative_path=? AND s.duration_seconds>0
                  AND s.byte_length=? AND s.file_volume=? AND s.file_id=?
                  AND e.directory_name='epoch-000000'
                  AND r.started_ms<=e.started_ms AND e.started_ms<=s.sealed_ms
                  AND s.sealed_ms<=e.ended_ms AND e.ended_ms<=r.finished_ms
                """, segmentRelative, segmentBytes.LongLength, segmentIdentity.Volume, segmentIdentity.FileId) == 1);
            Check(f.Store.Db.Scalar<long>("""
                SELECT COUNT(*) FROM gaps g JOIN recordings r ON r.id=g.recording_id
                WHERE g.id='owned-history-gap' AND g.precision='estimated'
                  AND g.cause='synthetic-history' AND r.started_ms<=g.start_ms
                  AND g.start_ms<g.end_ms AND g.end_ms<=r.finished_ms
                """) == 1);
        }
        var rows = BusinessSnapshot(f);
        var files = DurableFileSnapshot(f);
        var native = NativeMediaSnapshot(f);
        AssertPreserved();
        return AssertPreserved;

        void AssertPreserved()
        {
            // Preserve all fields, counters, bytes, membership and native identities.
            Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
            Check(NativeMediaSnapshot(f) == native);
            AssertFutureBooking(f, booking, metadataOnly: false);
            Check(OwnedFileDeletion.ReadDirectory(f.Store.MediaRoot) == rootIdentity);
            Check(OwnedFileDeletion.ReadFile(path) == identity);
            Check(File.ReadAllBytes(path).SequenceEqual(bytes));
            Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM recording_segments") == (retainedHistory ? 1 : 0));
            Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM recording_epochs") == (retainedHistory ? 1 : 0));
            Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM gaps") == (retainedHistory ? 1 : 0));
            Check(f.Store.Db.Scalar<long>("""
                SELECT COUNT(*) FROM recordings
                WHERE id='owned-history-recording-complete' AND has_media=1
                  AND gap_count=? AND coverage_uncertain=?
                """, retainedHistory ? 1 : 0, retainedHistory ? 1 : 0) == 1);
            Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM finalization_outputs WHERE state='published'") == 1);
            if (retainedHistory)
            {
                Check(OwnedFileDeletion.ReadFile(segmentPath) == segmentIdentity);
                Check(new FileInfo(segmentPath).Length == segmentBytes.LongLength);
                Check(File.ReadAllBytes(segmentPath).SequenceEqual(segmentBytes));
                Check(OwnedFileDeletion.ReadDirectory(Path.GetDirectoryName(segmentPath)!) == epochIdentity);
            }
            Check(!File.Exists(Path.Combine(f.Store.MediaRoot, staging.Replace('/', Path.DirectorySeparatorChar))));
            Check(f.StreamAccepts == 0 && f.Supervisor.IsEmpty);
        }
    }

    private static string NativeMediaSnapshot(Fixture f) => JsonSerializer.Serialize(
        Directory.EnumerateFileSystemEntries(f.Store.MediaRoot, "*", SearchOption.AllDirectories)
            .Prepend(f.Store.MediaRoot)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new
            {
                path = Path.GetRelativePath(f.Store.MediaRoot, path).Replace('\\', '/'),
                directory = Directory.Exists(path),
                identity = Directory.Exists(path)
                    ? OwnedFileDeletion.ReadDirectory(path) : OwnedFileDeletion.ReadFile(path)
            }).ToArray());

    private static async Task PublishedMediaPositive(Fixture f)
    {
        var assertPreserved = SeedMedia(f, retainedHistory: false);
        f.Terminal.MarkStartupComplete();
        var hold = await Begin(f);
        var probe = PrivateProbe(f);
        var shutdown = f.Host.WaitForShutdownAsync();
        Consume(f, hold);
        Check(f.Store.Activity.Snapshot() is { Phase: "terminal", ActiveOperations: 0 });
        assertPreserved();
        await shutdown.WaitAsync(Deadline);
        Check(f.Lifetime.ApplicationStopped.IsCancellationRequested);
        await AssertListenerStopped(f, probe);
        assertPreserved();
    }

    private static async Task RetainedMediaLifecycle(Fixture f)
    {
        var AssertPreserved = SeedMedia(f, retainedHistory: true);
        // Close the seed host before readiness; both following hosts run the real recorder.
        await f.Host.StopAsync().WaitAsync(Deadline);
        Check(f.Lifetime.ApplicationStopped.IsCancellationRequested);
        AssertPreserved();
        await f.ReopenActualRecorder();
        await StartAndStopConfiguredHost();
        await f.ReopenActualRecorder();
        await StartAndStopConfiguredHost();

        async Task StartAndStopConfiguredHost()
        {
            Check(!f.Lifetime.ApplicationStarted.IsCancellationRequested);
            var storage = f.Host.Services.GetRequiredService<StorageGate>();
            Check(storage.ConfigurationIssue() is null);
            AssertPreserved();
            await f.Host.StartAsync().WaitAsync(Deadline);
            Check(f.Lifetime.ApplicationStarted.IsCancellationRequested);
            AssertPreserved();
            var probe = PrivateProbe(f);
            var response = await f.ProbeAsync(probe);
            Check(response.Status == HttpStatusCode.OK && response.Body == "owned-private-probe");
            AssertPreserved();
            var shutdown = f.Host.WaitForShutdownAsync();
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (!f.Lifetime.ApplicationStopping.IsCancellationRequested)
            {
                ready.Token.ThrowIfCancellationRequested();
                var hold = await Begin(f, ct: ready.Token);
                try { Consume(f, hold, ready.Token); }
                catch (ActivityRefusal)
                {
                    f.Preserved(hold);
                    AssertPreserved();
                    Check(f.Store.Activity.Release(hold.Id));
                    await Task.Delay(20, ready.Token);
                }
            }
            Check(f.Store.Activity.Snapshot() is { Phase: "terminal", ActiveOperations: 0 });
            AssertPreserved();
            await shutdown.WaitAsync(Deadline);
            Check(f.Lifetime.ApplicationStopped.IsCancellationRequested);
            await AssertListenerStopped(f, probe);
            Check(storage.ConfigurationIssue() is null);
            AssertPreserved();
        }
    }

    private static IEnumerable<(string Name, Func<Fixture, Task> Run)> MediaNegativeCases(
        HashSet<string> acceptedBaselines)
    {
        var mutations = new (string Name, bool Retained, Action<Fixture> Mutate)[]
        {
            // Keep unsupported segment/epoch/gap rows out of published-only negatives.
            ("published-native-id", false, f => f.Store.Db.Transaction(() =>
            {
                // Change both references together so the journal remains reciprocal;
                // only comparison against the actual native file can reject this.
                f.Store.Db.Execute("UPDATE recordings SET published_file_id=published_file_id || '-changed' WHERE id='owned-history-recording-complete'");
                f.Store.Db.Execute("UPDATE finalization_outputs SET file_id=file_id || '-changed' WHERE recording_id='owned-history-recording-complete'");
            })),
            ("published-journal-size", false, f => f.Store.Db.Execute("UPDATE finalization_outputs SET byte_length=byte_length+1 WHERE recording_id='owned-history-recording-complete'")),
            ("finalization-writing", false, f => f.Store.Db.Execute("UPDATE finalization_outputs SET state='writing' WHERE recording_id='owned-history-recording-complete'")),
            ("unknown-extra-file", false, f => File.WriteAllBytes(Path.Combine(f.Store.MediaRoot, "owned-extra.ts"), new byte[] { 0x54, 0x51 })),
            ("storage-root-id", false, f => f.Store.Db.Execute("UPDATE settings SET root_file_id=root_file_id || '-changed' WHERE id=1")),
            ("open-epoch", true, f => f.Store.Db.Execute("UPDATE recording_epochs SET ended_ms=NULL WHERE recording_id='owned-history-recording-complete' AND epoch=0")),
            ("segment-native-identity-missing", true, f => f.Store.Db.Execute("UPDATE recording_segments SET file_volume=NULL,file_id=NULL WHERE id='owned-history-segment'")),
            ("orphan-segment", true, f => f.Store.Db.Execute("UPDATE recording_segments SET recording_id='owned-missing-recording' WHERE id='owned-history-segment'")),
            ("released-ingest-uncertain", false, f => f.Store.Db.Execute("UPDATE ingest_leases SET worker_state='uncertain' WHERE id='owned-history-ingest'")),
            ("browser-live", false, f => f.Store.Db.Execute("UPDATE playback_leases SET ended_ms=NULL,expires_ms=? WHERE id='owned-history-browser'", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000)),
            ("machine-live", false, f => f.Store.Db.Execute("UPDATE machine_playback_leases SET ended_ms=NULL,expires_ms=? WHERE id='owned-history-machine'", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000))
        };
        foreach (var mutation in mutations)
        {
            yield return ("media-refuses-" + mutation.Name, async f =>
            {
                // A refusal cannot qualify a negative until this exact seed shape
                // has passed its separate positive on another native fixture.
                // Main supplies a fresh fixture for this mutation.
                var baseline = mutation.Retained
                    ? "populated-inactive-retained-media-configured-lifecycle"
                    : "populated-published-media-positive";
                Check(acceptedBaselines.Contains(baseline));
                var assertBaseline = SeedMedia(f, mutation.Retained);
                assertBaseline();
                f.Terminal.MarkStartupComplete();
                var hold = await Begin(f);
                var originalRows = BusinessSnapshot(f);
                var originalFiles = DurableFileSnapshot(f);
                var originalNative = NativeMediaSnapshot(f);
                mutation.Mutate(f);
                var rows = BusinessSnapshot(f);
                var files = DurableFileSnapshot(f);
                var native = NativeMediaSnapshot(f);
                Check(rows != originalRows || files != originalFiles || native != originalNative);
                var refused = false;
                try { Consume(f, hold); }
                catch (ActivityRefusal ex) when (ex.GetType() == typeof(ActivityRefusal)) { refused = true; }
                Check(refused);
                f.Preserved(hold);
                Check(f.Store.Activity.Snapshot().ActiveOperations == 0);
                Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
                Check(NativeMediaSnapshot(f) == native);
                Check(f.Supervisor.IsEmpty && f.StreamAccepts == 0);
                var response = await f.ProbeAsync(PrivateProbe(f));
                Check(response.Status == HttpStatusCode.ServiceUnavailable);
                f.Preserved(hold);
                Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
                Check(NativeMediaSnapshot(f) == native);
                Check(f.Supervisor.IsEmpty && f.StreamAccepts == 0);
            });
        }
    }

    private static IEnumerable<(string Name, Func<Fixture, Task> Run)> PopulatedNegativeCases()
    {
        var mutations = new (string Name, Action<Fixture, ScheduleResult> Mutate)[]
        {
            ("future-booking-due", (f, b) => f.Store.Db.Execute(
                "UPDATE jobs SET start_ms=?,end_ms=? WHERE id=?",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1000,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000, b.JobId)),
            ("job-unknown", (f, b) => f.Store.Db.Execute("UPDATE jobs SET state='unknown' WHERE id=?", b.JobId)),
            ("job-recording", (f, b) => f.Store.Db.Execute("UPDATE jobs SET state='recording' WHERE id=?", b.JobId)),
            ("job-finalizing", (f, b) => f.Store.Db.Execute("UPDATE jobs SET state='finalizing' WHERE id=?", b.JobId)),
            ("job-blocked", (f, b) => f.Store.Db.Execute("UPDATE jobs SET state='blocked' WHERE id=?", b.JobId)),
            ("recording-unknown", (f, _) => f.Store.Db.Execute("UPDATE recordings SET status='unknown' WHERE id='owned-history-recording-complete'")),
            ("deletion-pending", (f, _) => f.Store.Db.Execute("UPDATE recordings SET deletion_state='pending' WHERE id='owned-history-recording-complete'")),
            ("orphan-job-link", (f, b) => f.Store.Db.Execute("UPDATE jobs SET recording_id='owned-missing-recording' WHERE id=?", b.JobId)),
            ("released-ingest-uncertain", (f, _) => f.Store.Db.Execute("UPDATE ingest_leases SET worker_state='uncertain' WHERE id='owned-history-ingest'")),
            ("ingest-active", (f, _) => f.Store.Db.Execute("UPDATE ingest_leases SET state='active' WHERE id='owned-history-ingest'")),
            ("released-ingest-local-close-null", (f, _) => f.Store.Db.Execute("UPDATE ingest_leases SET local_closed_ms=NULL WHERE id='owned-history-ingest'")),
            ("browser-live", (f, _) => f.Store.Db.Execute("UPDATE playback_leases SET ended_ms=NULL,expires_ms=? WHERE id='owned-history-browser'", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000)),
            ("machine-live", (f, _) => f.Store.Db.Execute("UPDATE machine_playback_leases SET ended_ms=NULL,expires_ms=? WHERE id='owned-history-machine'", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000)),
            ("browser-historical-end-null", (f, _) => f.Store.Db.Execute("UPDATE playback_leases SET ended_ms=NULL WHERE id='owned-history-browser'")),
            ("machine-historical-end-null", (f, _) => f.Store.Db.Execute("UPDATE machine_playback_leases SET ended_ms=NULL WHERE id='owned-history-machine'")),
            ("automatic-status-quarantined", (f, _) => f.Store.Db.Execute("INSERT INTO automatic_guide_refresh_status(source_id,last_code,quarantined) VALUES('owned-source','automatic-refresh-not-due',1)")),
            ("automatic-run-residue", (f, _) => f.Store.Db.Execute("UPDATE automatic_guide_refresh_run SET source_id='owned-source',source_version=1,actor_user_id=?,actor_auth_version=1,started_ms=? WHERE id=1", Actor, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 60000))
        };
        foreach (var mutation in mutations)
        {
            // Main supplies a fresh native fixture for each independently reported case.
            yield return ("populated-refuses-" + mutation.Name, async f =>
            {
                var booking = SeedPopulated(f);
                SeedInactiveLeaseHistory(f);
                f.Terminal.MarkStartupComplete();
                var hold = await Begin(f);
                var original = BusinessSnapshot(f);
                mutation.Mutate(f, booking);
                var rows = BusinessSnapshot(f);
                var files = DurableFileSnapshot(f);
                Check(rows != original);
                var refused = false;
                try { Consume(f, hold); }
                catch (ActivityRefusal ex) when (ex.GetType() == typeof(ActivityRefusal)) { refused = true; }
                Check(refused);
                f.Preserved(hold);
                Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
                Check(f.Supervisor.IsEmpty && f.StreamAccepts == 0);
            });
        }
    }

    private static async Task PopulatedDrain(Fixture f)
    {
        var booking = SeedPopulated(f);
        f.Terminal.MarkStartupComplete();
        var rows = BusinessSnapshot(f);
        var files = DurableFileSnapshot(f);
        var entry = f.Store.Activity.TryEnter(out var refusal);
        Check(entry is not null && refusal is null);
        Task<ActivityHold>? pending = null;
        try
        {
            pending = Begin(f);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (f.Store.Activity.Snapshot().Phase != "draining")
            {
                deadline.Token.ThrowIfCancellationRequested();
                Check(!pending.IsCompleted);
                await Task.Yield();
            }
            Check(f.Store.Activity.Snapshot().ActiveOperations == 1);
            Check(!pending.IsCompleted);
            Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);
            Check(!f.Lifetime.ApplicationStopping.IsCancellationRequested);
        }
        finally { entry!.Dispose(); }
        var hold = await pending!.WaitAsync(Deadline);
        f.Preserved(hold);
        Check(f.Store.Activity.Snapshot().ActiveOperations == 0);
        Check(BusinessSnapshot(f) == rows && DurableFileSnapshot(f) == files);

        // A changed census after drain must be checked at Consume, not cached at Begin.
        f.Store.Db.Transaction(() =>
        {
            f.Store.Db.Execute("UPDATE jobs SET state='recording',version=version+1 WHERE id=?", booking.JobId);
            f.Store.Db.Execute("UPDATE recordings SET started_ms=?,version=version+1 WHERE id=?",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), booking.RecordingId);
        });
        var changed = BusinessSnapshot(f);
        Check(changed != rows);
        Refuses(() => Consume(f, hold));
        f.Preserved(hold);
        Check(BusinessSnapshot(f) == changed && DurableFileSnapshot(f) == files);
        Check(f.Supervisor.IsEmpty);
    }

    private static async Task Positive(Fixture f)
    {
        Check(f.Lifetime.ApplicationStarted.IsCancellationRequested);
        var addresses = f.Host.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>();
        Check(addresses is not null);
        var listener = new Uri(addresses!.Addresses.Single());
        Check(listener.Scheme == "http" && listener.Host == "127.0.0.1" && listener.Port > 0);
        var probe = new Uri(listener, "/owned-private-probe");
        var response = await f.ProbeAsync(probe);
        Check(response.Status == HttpStatusCode.OK && response.Body == "owned-private-probe");
        f.Terminal.MarkStartupComplete(); // Unit readiness seam, not RecorderService qualification.
        var h = await Begin(f, 500);
        var callbackOracle = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stoppingCallback = f.Lifetime.ApplicationStopping.Register(() =>
        {
            try
            {
                AssertTerminal();
                // Cross the actual hold expiry while StopApplication is invoking callbacks.
                while (DateTimeOffset.UtcNow <= h.ExpiresAtUtc)
                {
                    var remaining = h.ExpiresAtUtc - DateTimeOffset.UtcNow;
                    if (remaining > TimeSpan.Zero) Thread.Sleep(remaining);
                }
                AssertTerminal();
                callbackOracle.TrySetResult(true);
            }
            catch
            {
                // Host cancellation may catch callback exceptions: preserve an explicit oracle.
                callbackOracle.TrySetResult(false);
            }
        });
        var shutdown = f.Host.WaitForShutdownAsync();
        Consume(f, h);
        Check(f.Lifetime.ApplicationStopping.IsCancellationRequested);
        await shutdown.WaitAsync(Deadline);
        Check(f.Lifetime.ApplicationStopped.IsCancellationRequested);
        Check(await callbackOracle.Task.WaitAsync(Deadline));
        var listenerStopped = false;
        try { await f.ProbeAsync(probe); }
        catch (HttpRequestException ex) when (ex.StatusCode is null) { listenerStopped = true; }
        Check(listenerStopped);

        void AssertTerminal()
        {
            Check(f.Store.Activity.Snapshot() is { Phase: "terminal", ActiveOperations: 0 });
            using var work = f.Store.Activity.TryEnter(out var workRefusal);
            using var intake = f.Store.Activity.TryEnterIntake(out var intakeRefusal);
            Check(work is null && workRefusal is not null && intake is null && intakeRefusal is not null);
            Check(!f.Store.Activity.Release(h.Id));
            Refuses(() => Consume(f, h));
        }
        Refuses(() => Consume(f, h));
        Check(!f.Store.Activity.Release(h.Id));
        await Elapse(h);
        using var ct = new CancellationTokenSource();
        ct.Cancel();
        await Cancels(() => { Consume(f, h, ct.Token); return Task.CompletedTask; });
        Check(!f.Store.Activity.Release(h.Id));
        Check(f.Store.Activity.Snapshot().Phase == "terminal");
        using var work = f.Store.Activity.TryEnter(out var workRefusal);
        using var intake = f.Store.Activity.TryEnterIntake(out var intakeRefusal);
        Check(work is null && workRefusal is not null && intake is null && intakeRefusal is not null);
    }

    private sealed class Fixture
    {
        internal required IHost Host;
        internal required string Root;
        internal required string Marker;
        private System.Net.Sockets.TcpListener? streamSentinel;
        private Task? streamSentinelTask;
        private int streamAccepts;
        private int streamSentinelStopping;
        internal int StreamAccepts => Volatile.Read(ref streamAccepts);

        internal string StartStreamSentinel()
        {
            if (streamSentinel is null)
            {
                var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                streamSentinel = listener;
                streamSentinelTask = ObserveAccepts(listener);
            }
            var endpoint = (IPEndPoint)streamSentinel.LocalEndpoint;
            return "http://127.0.0.1:" + endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/owned-stream-sentinel";
        }

        private async Task ObserveAccepts(System.Net.Sockets.TcpListener listener)
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref streamAccepts);
                }
            }
            catch (System.Net.Sockets.SocketException) when (Volatile.Read(ref streamSentinelStopping) != 0) { }
            catch (ObjectDisposedException) when (Volatile.Read(ref streamSentinelStopping) != 0) { }
        }

        private async Task StopStreamSentinel()
        {
            if (streamSentinel is null) return;
            Interlocked.Exchange(ref streamSentinelStopping, 1);
            streamSentinel.Stop();
            await streamSentinelTask!.WaitAsync(Deadline);
        }

        internal DvrStore Store => Host.Services.GetRequiredService<DvrStore>();
        internal ProcessSupervisor Supervisor => Host.Services.GetRequiredService<ProcessSupervisor>();
        internal TerminalQuiescence Terminal => Host.Services.GetRequiredService<TerminalQuiescence>();
        internal IHostApplicationLifetime Lifetime => Host.Services.GetRequiredService<IHostApplicationLifetime>();

        internal async Task ReopenActualRecorder()
        {
            Check(Lifetime.ApplicationStopped.IsCancellationRequested);
            Host.Dispose();
            var reopened = await Create(actualRecorder: true, start: false, existing: this);
            Host = reopened.Host;
        }

        internal static async Task<Fixture> Create(bool actualRecorder = false, bool start = true, Fixture? existing = null)
        {
            if (!OperatingSystem.IsWindows()
                || Environment.GetEnvironmentVariable("DVR_STATE_ROOT") is not null
                || Environment.GetEnvironmentVariable("DVR_MEDIA_ROOT") is not null) throw new Prerequisite();
            var temp = Path.GetFullPath(Path.GetTempPath());
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GlobalMemoryStatusEx(ref memory) || memory.AvailablePhysical <= 3UL * 1024 * 1024 * 1024
                || string.Equals(Environment.GetEnvironmentVariable("DVR_TEST_FAKE_SECRET_STORE"), "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Environment.GetEnvironmentVariable("DVR_TEST_SKIP_ACL"), "true", StringComparison.OrdinalIgnoreCase)) throw new Prerequisite();
            var root = existing?.Root ?? Path.Combine(temp, "Dvr-TerminalQuiescence-" + Guid.NewGuid().ToString("N"));
            var marker = existing?.Marker ?? Guid.NewGuid().ToString("N");
            if (existing is null)
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(Path.Combine(root, ".owned-test"), marker);
            }
            else
            {
                Check(Path.GetDirectoryName(Path.GetFullPath(root))!.Equals(
                    Path.TrimEndingDirectorySeparator(temp), StringComparison.OrdinalIgnoreCase));
                Check(Path.GetFileName(root).StartsWith("Dvr-TerminalQuiescence-", StringComparison.Ordinal));
                Check(File.ReadAllText(Path.Combine(root, ".owned-test")) == marker);
                Check(Directory.Exists(Path.Combine(root, "state")));
                Check(Directory.Exists(Path.Combine(root, "media")));
            }
            IHost? host = null;
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    Args = Array.Empty<string>(),
                    EnvironmentName = Environments.Production
                });
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Logging.ClearProviders();
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Dvr:StateRoot"] = Path.Combine(root, "state"),
                    ["Dvr:MediaRoot"] = Path.Combine(root, "media"),
                    ["Dvr:FfmpegPath"] = MediaTools.Resolve("ffmpeg", null),
                    ["Dvr:FfprobePath"] = MediaTools.Resolve("ffprobe", null)
                });
                Directory.CreateDirectory(Path.Combine(root, "media"));
                builder.Services.AddSingleton<DvrStore>(sp => new(sp.GetRequiredService<IConfiguration>()));
                builder.Services.AddSingleton<ProcessSupervisor>();
                builder.Services.AddSingleton<TerminalQuiescence>(sp => new(
                    sp.GetRequiredService<DvrStore>(), sp.GetRequiredService<ProcessSupervisor>(),
                    sp.GetRequiredService<IHostApplicationLifetime>()));
                if (actualRecorder)
                {
                    if (!File.Exists(builder.Configuration["Dvr:FfmpegPath"])
                        || !File.Exists(builder.Configuration["Dvr:FfprobePath"])) throw new Prerequisite();
                    builder.Services.AddSingleton<StorageGate>();
                    builder.Services.AddSingleton<ReadOnlyStorageObservation>();
                    builder.Services.AddHostedService<RecorderService>();
                }
                var app = builder.Build();
                host = app;
                var store = app.Services.GetRequiredService<DvrStore>();
                app.Use(async (context, next) =>
                {
                    using var entry = store.Activity.TryEnterIntake(out _);
                    if (entry is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        return;
                    }
                    await next(context);
                    await context.Response.CompleteAsync();
                });
                app.MapGet("/owned-private-probe", () => Results.Text("owned-private-probe"));
                var f = new Fixture { Host = host, Root = root, Marker = marker };
                _ = f.Terminal;
                if (existing is null)
                    f.Store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES(?,?,?,1,0)",
                        Actor, Actor, "synthetic-actor-row-not-a-session");
                else
                    Check(f.Store.Db.Scalar<long>("SELECT COUNT(*) FROM users WHERE id=? AND auth_version=1", Actor) == 1);
                if (start) await host.StartAsync().WaitAsync(Deadline);
                return f;
            }
            catch
            {
                host?.Dispose();
                if (existing is null) DeleteOwned(root, marker);
                throw;
            }
        }

        internal async Task<(HttpStatusCode Status, string Body)> ProbeAsync(Uri address)
        {
            using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = Deadline };
            using var response = await client.GetAsync(address);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        internal void Preserved(ActivityHold h)
        {
            Check(Store.Activity.IsHeldBy(h.Id));
            Check(Store.Activity.Snapshot().Phase == "held");
            Check(!Lifetime.ApplicationStopping.IsCancellationRequested);
        }

        internal async Task Cleanup()
        {
            try { await Host.StopAsync().WaitAsync(Deadline); }
            finally
            {
                try { Host.Dispose(); }
                finally
                {
                    try { await StopStreamSentinel(); }
                    finally { DeleteOwned(Root, Marker); }
                }
            }
        }

        private static void DeleteOwned(string root, string marker)
        {
            var full = Path.GetFullPath(root);
            Check(string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase));
            Check(Path.GetFileName(full).StartsWith("Dvr-TerminalQuiescence-", StringComparison.Ordinal));
            Check(File.ReadAllText(Path.Combine(full, ".owned-test")) == marker);
            Directory.Delete(full, true);
            Check(!Directory.Exists(full));
        }
    }

    private sealed class AssertionFailure(int line = 0) : Exception { internal int Line { get; } = line; }
    private sealed class Prerequisite : Exception { }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);
}
