using System.Diagnostics;
using System.Text.Json;

namespace Dvr.Host;

// The recorder's main loop ticks this. Work that may rightly take long says so, and then a missing tick means nothing.
internal static class Heartbeat
{
    private static long beats;
    private static int busy;
    internal static long Beats => Interlocked.Read(ref beats);
    internal static bool Busy => Volatile.Read(ref busy) > 0;
    internal static void Beat() => Interlocked.Increment(ref beats);
    internal static IDisposable Long() { Interlocked.Increment(ref busy); return new Done(); }
    private sealed class Done : IDisposable { public void Dispose() { Interlocked.Decrement(ref busy); Beat(); } }
}

// Restarts the DVR when it is running but no longer doing anything. It watches from a thread of its own, which keeps
// going when everything else is stuck. Bookings carry on by themselves after a restart, as after a power cut.
internal sealed class SelfRepair(DvrStore store, IConfiguration config, ILogger<SelfRepair> logger) : BackgroundService
{
    internal const string RestartArgument = "--restart-after", CrashArgument = "--restart-if-crashed";
    internal const int MostRestarts = 3;
    private const string Notes = "self-restarts.json";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await WatchFreeze(ct);
        if (!ProviderFeed.Fixture || Restarts(store.StateRoot).Count > 0) return;
        if (config.GetValue("Dvr:TestCrashAfterSeconds", 0) is > 0 and var crash) { await Task.Delay(crash * 1000, ct); new Thread(() => throw new InvalidOperationException("synthetic-crash")).Start(); }
        if (config.GetValue("Dvr:TestBreakAfterSeconds", 0) is > 0 and var broken) { await Task.Delay(broken * 1000, ct); throw new InvalidOperationException("synthetic-broken-worker"); }
    }

    private Task WatchFreeze(CancellationToken ct)
    {
        var limit = config.GetValue("Dvr:FrozenSeconds", 300);
        if (limit <= 0 || Debugger.IsAttached) return Task.CompletedTask;
        new Thread(() => Watch(TimeSpan.FromSeconds(limit / 10.0), ct)) { IsBackground = true, Name = "self-repair", Priority = ThreadPriority.AboveNormal }.Start();
        if (ProviderFeed.Fixture && config.GetValue("Dvr:TestFreezeAfterSeconds", 0) is > 0 and var after)
            new Thread(() => { Thread.Sleep(after * 1000); if (Restarts(store.StateRoot).Count == 0) store.Db.Transaction(() => Thread.Sleep(Timeout.Infinite)); }) { IsBackground = true }.Start();
        return Task.CompletedTask;
    }

    private void Watch(TimeSpan every, CancellationToken ct)
    {
        var judge = new Pulse();
        Task? asked = null;
        while (!ct.WaitHandle.WaitOne(every))
        {
            // Answered at all is enough. An error is an answer too.
            var answered = asked is null || asked.IsCompleted;
            if (answered) { _ = asked?.Exception; asked = Task.Run(store.Db.Ping, CancellationToken.None); }
            if (judge.Observe(answered, Heartbeat.Beats, Heartbeat.Busy, store.Db.Steps) is not { } reason) continue;
            if (ct.IsCancellationRequested) return;
            if (!Allowed(store.StateRoot, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            {
                logger.LogCritical("The DVR is stuck ({Reason}) and has already restarted itself {Count} times today, so it is left as it is.", reason, MostRestarts);
                return;
            }
            logger.LogCritical("The DVR is stuck ({Reason}) and restarts itself.", reason);
            try
            {
                Process.Start(Helper(store.StateRoot))!.Dispose();
            }
            catch (Exception ex) { logger.LogCritical("The restart could not be prepared ({Type}).", ex.GetType().Name); return; }
            Process.GetCurrentProcess().Kill(); // A normal stop would wait for the very thing that is stuck.
        }
    }

    // Counts checks, not minutes: after the PC has slept, the clock says hours have passed though nothing was wrong.
    internal sealed class Pulse
    {
        private int silent, idle;
        private long beats = -1, steps = -1;
        // A big guide update holds the database for minutes. Everyone else waits for it, but its own work goes on,
        // and killing it would only make it start over.
        internal string? Observe(bool answered, long now, bool busy, long work)
        {
            silent = answered || work != steps ? 0 : silent + 1;
            idle = now == 0 || busy || now != beats || !answered ? 0 : idle + 1;
            (beats, steps) = (now, work);
            return silent >= 10 ? "database" : idle >= 20 ? "recorder" : null;
        }
    }

    // Notes one more restart, unless there have been enough for one day.
    internal static bool Allowed(string stateRoot, long now)
    {
        var earlier = Restarts(stateRoot);
        if (earlier.Count(at => at > now - 86_400_000) >= MostRestarts) return false;
        try { File.WriteAllText(Path.Combine(stateRoot, Notes), JsonSerializer.Serialize(earlier.Append(now).TakeLast(20))); return true; }
        // Without the note nothing would end a round of restarts.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Windows gives a program that breaks down one of these codes. Somebody ending it, or signing out, is left alone.
    internal static bool Crashed(int code) => unchecked((uint)code) is >= 0x80000000 and not (0xFFFFFFFF or 0xC000013A or 0xC0000142);

    // A worker that breaks down takes the whole DVR with it, and that looks just like being asked to stop.
    internal static bool Broke(IEnumerable<IHostedService> workers) => workers.OfType<BackgroundService>().Any(worker => worker.ExecuteTask is { IsFaulted: true });
    internal const int BrokenWorker = unchecked((int)0xE0445652);

    // Windows holds on to a crashed program for up to a minute to report it, still with its files and port, and the next one
    // needs those. So it ends at once, with a note of where it broke. Never the message: that can hold a provider's link.
    private static void EndAtOnce(string stateRoot) => AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        try { TidyFolder.Note(Path.Combine(stateRoot, "logs", "crash.log"), $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {e.ExceptionObject.GetType().Name}{Environment.NewLine}{(e.ExceptionObject as Exception)?.StackTrace}{Environment.NewLine}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        TerminateProcess(new IntPtr(-1), 0xE0434352);
    };
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);

    // systemd, launchd, Docker and the Windows service manager start a crashed DVR again by themselves. For one started
    // from a shortcut or at sign-in, a second copy of the program waits next to it for the same purpose.
    internal static void WatchForCrash(string stateRoot, IConfiguration config, ILogger log)
    {
        if (!OperatingSystem.IsWindows() || Debugger.IsAttached || config.GetValue("Dvr:FrozenSeconds", 300) <= 0 ||
            Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()) return;
        EndAtOnce(stateRoot);
        try { Process.Start(Helper(stateRoot, CrashArgument))!.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { log.LogWarning("Nothing watches for a crash ({Type}).", ex.GetType().Name); }
    }

    internal static IReadOnlyList<long> Restarts(string stateRoot)
    {
        try { return JsonSerializer.Deserialize<long[]>(File.ReadAllText(Path.Combine(stateRoot, Notes))) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    // The same program with the same arguments, folder and settings, asked to wait until this one is gone.
    private static ProcessStartInfo Helper(string stateRoot, string argument = RestartArgument)
    {
        var start = Same(Environment.GetCommandLineArgs());
        var entry = start.ArgumentList.Count > 0 && start.ArgumentList[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        start.ArgumentList.Insert(entry, argument);
        start.ArgumentList.Insert(entry + 1, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Insert(entry + 2, stateRoot);
        return start;
    }

    // Asked for on the Settings page. A Windows service is only started again when it ends unexpectedly.
    internal static void RestartSoon(string stateRoot, IHostApplicationLifetime app)
    {
        Process.Start(Helper(stateRoot))!.Dispose();
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()) Process.GetCurrentProcess().Kill();
            app.StopApplication();
        });
    }

    private static ProcessStartInfo Same(string[] command)
    {
        var program = Environment.ProcessPath!;
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.CurrentDirectory };
        // Under dotnet.exe the first entry is the app's own dll, which has to be passed on.
        var hosted = Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        foreach (var arg in hosted ? command : command[1..]) if (arg != StartUp.OpenArgument) start.ArgumentList.Add(arg);
        return start;
    }

    // Runs in the waiting helper. Starts the DVR again unless something else, such as a service manager, already did.
    internal static bool Relaunch(string[] args)
    {
        if (args.Length < 3 || args[0] is not (RestartArgument or CrashArgument) || !int.TryParse(args[1], out var pid)) return false;
        var crash = args[0] == CrashArgument;
        try
        {
            using var old = Process.GetProcessById(pid);
            _ = old.SafeHandle; // Held on to, or the way it ended is forgotten with it.
            if (!old.WaitForExit(crash ? -1 : 120_000)) return true;
            if (crash && !Crashed(old.ExitCode)) return true;
        }
        catch (ArgumentException) { if (crash) return true; }
        catch (Exception ex) when (crash && ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        for (var i = 0; i < 10; i++)
        {
            Thread.Sleep(1000);
            if (Taken(args[2])) return true;
        }
        if (crash && !Allowed(args[2], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) return true;
        var command = Environment.GetCommandLineArgs().ToList();
        command.RemoveRange(command.IndexOf(args[0]), 3);
        Process.Start(Same(command.ToArray()))!.Dispose();
        return true;
    }

    private static bool Taken(string stateRoot)
    {
        try { using var file = new FileStream(Path.Combine(stateRoot, ".host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (IOException) { return true; }
    }
}

// Every night: checks the database and keeps a copy for each day of the week. A bad copy never replaces a good one.
internal sealed class NightlyCare(DvrStore store, IHostApplicationLifetime app, ILogger<NightlyCare> logger) : BackgroundService
{
    internal static void Initialize(NativeSqlite db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS database_care(id INTEGER PRIMARY KEY CHECK(id=1),ok_ms INTEGER,tried_ms INTEGER,error TEXT,since_ms INTEGER NOT NULL);
        """);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var now = DateTimeOffset.UtcNow;
            try { if (Due(store, TimeZoneInfo.ConvertTime(now, HomeTime.Zone))) await Task.Run(() => Run(store, now), ct);
                if (await Task.Run(() => DamagedDatabase.Replace(store, now.ToUnixTimeMilliseconds()), ct))
                {
                    logger.LogCritical("The database is damaged. The DVR restarts with the last good copy.");
                    SelfRepair.RestartSoon(store.StateRoot, app);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning("The nightly database copy failed ({Type})", ex.GetType().Name); }
        }
    }

    internal static bool Due(DvrStore store, DateTimeOffset local)
    {
        var row = store.Db.Query("SELECT ok_ms,tried_ms FROM database_care WHERE id=1").SingleOrDefault();
        long now = local.ToUnixTimeMilliseconds(), ok = row?["ok_ms"] as long? ?? 0, tried = row?["tried_ms"] as long? ?? 0;
        if (now - tried < 3_000_000) return false;
        // Best while nothing is recorded, but not later than five.
        if (local.Hour is 3 or 4 && now - ok <= 36 * 3_600_000L && !QuietTime.Now(store, now)) return false;
        // At night, or as soon as possible when the PC was off for a night.
        return local.Hour is >= 3 and < 6 ? now - ok > 12 * 3_600_000L : now - ok > 36 * 3_600_000L;
    }

    internal static string Folder(DvrStore store) => Path.Combine(store.StateRoot, "backups");

    internal static bool Run(DvrStore store, DateTimeOffset now)
    {
        var ms = now.ToUnixTimeMilliseconds();
        store.Db.Execute("INSERT INTO database_care(id,tried_ms,since_ms) VALUES(1,?,?) ON CONFLICT(id) DO UPDATE SET tried_ms=excluded.tried_ms", ms, ms);
        var folder = Directory.CreateDirectory(Folder(store)).FullName;
        var made = Path.Combine(folder, "making.sqlite3");
        string? error = null;
        try
        {
            var path = Path.Combine(store.StateRoot, "dvr.sqlite3");
            if (Volumes.FreeBytes(folder) < 3 * new FileInfo(path).Length) error = "no-room";
            else
            {
                Clear(made);
                // A connection of its own, so recordings carry on while this one reads.
                using (var own = new NativeSqlite(path))
                {
                    if (!Sound(own)) error = "damaged";
                    else own.Execute($"VACUUM INTO '{made.Replace("'", "''", StringComparison.Ordinal)}'");
                }
                if (error is null) { using var copy = new NativeSqlite(made); if (!Sound(copy)) error = "copy-damaged"; }
                if (error is null) OwnBackups.Make(store, now, made);
                if (error is null) File.Move(made, Path.Combine(folder, $"dvr-{TimeZoneInfo.ConvertTime(now, HomeTime.Zone).DayOfWeek}.sqlite3"), overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NativeSqliteException) { error = "copy-failed"; }
        finally { try { Clear(made); } catch (IOException) { } }
        store.Db.Execute("UPDATE database_care SET error=?,ok_ms=CASE WHEN ? IS NULL THEN ? ELSE ok_ms END WHERE id=1", error, error, ms);
        return error is null;
    }

    internal static void Clear(string path) { foreach (var end in new[] { "", "-wal", "-shm", "-journal" }) if (File.Exists(path + end)) File.Delete(path + end); }

    internal static bool Sound(NativeSqlite db)
    {
        try { return db.Scalar<string>("PRAGMA quick_check(1)") == "ok"; }
        catch (NativeSqliteException) { return false; }
    }

    internal static IEnumerable<HealthWarning> Warnings(DvrStore store, DateTimeOffset now)
    {
        var ms = now.ToUnixTimeMilliseconds();
        string When(long at) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(at), HomeTime.Zone).ToString("MMMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        if (SelfRepair.Restarts(store.StateRoot) is [.., var last] && last > ms - 2 * 86_400_000L)
            yield return new($"self-restart-{last}", false, $"The DVR had stopped working and restarted itself on {When(last)}.");
        if (store.Db.Query("SELECT restored_from,restored_ms FROM own_backups WHERE id=1").SingleOrDefault() is { } back && back["restored_ms"] is long put && put > ms - 3 * 86_400_000L &&
            back["restored_from"] is string from && from.StartsWith(DamagedDatabase.Nightly, StringComparison.Ordinal) && long.TryParse(from[DamagedDatabase.Nightly.Length..], out var made))
            yield return new($"database-replaced-{put}", false, $"The DVR\u2019s database was damaged, so the copy from {When(made)} was put back. Check anything you booked or changed after that.");
        if (store.Db.Query("SELECT * FROM database_care WHERE id=1").SingleOrDefault() is not { } row) yield break;
        var copy = row["ok_ms"] is long ok ? $"The last good copy is from {When(ok)}." : "There is no good copy yet.";
        if (row["error"] is "damaged") yield return new("database-damaged", true, $"The DVR\u2019s database has a fault. {copy} Copies are in the backups folder next to the database.");
        else if (row["error"] is "no-room") yield return new("database-no-room", true, $"There is too little room on the system drive for the nightly database copy. {copy}");
        else if (row["error"] is string && ms - (row["ok_ms"] as long? ?? (long)row["since_ms"]!) > 2 * 86_400_000L) yield return new("database-copy-old", false, $"The nightly database copy keeps failing. {copy}");
    }

    internal static object Report(DvrStore store)
    {
        var row = store.Db.Query("SELECT * FROM database_care WHERE id=1").SingleOrDefault();
        return new { lastOkMs = row?["ok_ms"], error = row?["error"], restarts = SelfRepair.Restarts(store.StateRoot) };
    }
}
