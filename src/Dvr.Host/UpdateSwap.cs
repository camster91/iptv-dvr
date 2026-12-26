using System.Diagnostics;
using System.Text.Json;

namespace Dvr.Host;

internal sealed record UpdatePlan(string App, string Fresh, string State, int Pid, string[] Args, string Url, string From, string To);
internal sealed record UpdateResult(string State, string From, string To, long AtMs);
// What touches real programs, so the rest can be tried without them. Runs: did the app just started turn out to work?
internal sealed record SwapSteps(Action<string> End, Action<string> Start, Func<bool> Runs, int Tries = 60);

// Runs in a copy of the old version while the DVR is off: puts the new one in place, watches it start, and puts the old one
// back with the database it had when the new one doesn't work.
internal static class UpdateSwap
{
    internal const string Argument = "--finish-update", Updated = "updated", RolledBack = "rolled-back", NotStarted = "not-started", Stuck = "stuck";
    private const string PlanFile = "plan.json", ResultFile = "result.json", StartedFile = "started.txt";
    private static readonly string[] Database = ["dvr.sqlite3", "dvr.sqlite3-wal", "dvr.sqlite3-shm", "dvr.sqlite3-journal"];

    internal static string Folder(string state) => Path.Combine(state, "update");
    // Outside that folder, which is emptied for every update.
    private static string ResultPath(string state) => Path.Combine(state, "logs", "update-" + ResultFile);

    internal static void Begin(UpdatePlan plan, string helper)
    {
        var file = Path.Combine(Folder(plan.State), PlanFile);
        File.WriteAllText(file, JsonSerializer.Serialize(plan));
        var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(helper)! };
        start.ArgumentList.Add(Argument); start.ArgumentList.Add(file);
        Process.Start(start)!.Dispose();
    }

    // The new version says here that it got as far as answering.
    internal static void Started(string state)
    {
        try { if (File.Exists(Path.Combine(Folder(state), PlanFile))) File.WriteAllText(Path.Combine(Folder(state), StartedFile), BeforeUpdate.Version); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static bool Finish(string[] args)
    {
        if (args.Length != 2 || args[0] != Argument) return false;
        var plan = JsonSerializer.Deserialize<UpdatePlan>(File.ReadAllText(args[1]))!;
        try { using var old = Process.GetProcessById(plan.Pid); old.WaitForExit(120_000); } catch (ArgumentException) { }
        if (Run(plan, new(End, app => Start(app, plan), () => Works(plan))) == Updated) Relabel(plan);
        File.Delete(args[1]);
        return true;
    }

    internal static string Run(UpdatePlan plan, SwapSteps steps)
    {
        string old = Free(plan.App + AppUpdate.OldEnding, plan.App), failed = Free(plan.App + AppUpdate.FailedEnding, null), kept = Path.Combine(Folder(plan.State), "before");
        string Say(string state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ResultPath(plan.State))!);
            File.WriteAllText(ResultPath(plan.State), JsonSerializer.Serialize(new UpdateResult(state, plan.From, plan.To, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            return state;
        }
        steps.End(plan.App);
        try
        {
            Keep(plan.State, kept);
            Move(plan.App, old, steps.Tries);
            try { Move(plan.Fresh, plan.App, steps.Tries); } catch (Exception ex) when (Files(ex)) { Move(old, plan.App, steps.Tries); throw; }
        }
        catch (Exception ex) when (Files(ex))
        {
            if (Directory.Exists(plan.App)) { steps.Start(plan.App); Drop(plan.Fresh); }
            return Say(NotStarted);
        }
        steps.Start(plan.App);
        if (steps.Runs())
        {
            if (NothingLost(old, plan.App)) Drop(old);
            return Say(Updated);
        }
        steps.End(plan.App);
        // The database first: if that fails, or the power goes out, the new version is still in place and can go on with it.
        try { PutBack(plan.State, kept, steps.Tries); Move(plan.App, failed, steps.Tries); Move(old, plan.App, steps.Tries); }
        catch (Exception ex) when (Files(ex))
        {
            // It may only have been slow. A DVR that might work is better than none.
            if (!Directory.Exists(plan.App)) try { Move(failed, plan.App, steps.Tries); } catch (Exception again) when (Files(again)) { }
            if (Directory.Exists(plan.App)) steps.Start(plan.App);
            return Say(Stuck);
        }
        steps.Start(plan.App);
        Drop(failed);
        return Say(RolledBack);
    }

    private static bool Files(Exception ex) => ex is IOException or UnauthorizedAccessException;
    private static void Drop(string folder) => TidyFolder.Remove(folder);

    // Everything in there that isn't the app's own was copied before. If something was added since, the folder stays.
    private static bool NothingLost(string old, string app)
    {
        try { return AppUpdate.Extra(old).All(x => File.Exists(Path.Combine(app, x))); }
        catch (Exception ex) when (Files(ex)) { return false; }
    }

    // An earlier update can have left its folder behind, because it was in use or holds something of the owner's.
    // app: where those files have to be too before it may go. Null when it only ever held a version that didn't work.
    private static string Free(string folder, string? app)
    {
        if (Directory.Exists(folder) && (app is null || NothingLost(folder, app))) Drop(folder);
        var free = folder;
        for (var n = 2; Directory.Exists(free); n++) free = folder + "-" + n;
        return free;
    }

    // A virus scanner or an open Explorer window can hold on to a file or folder for a moment.
    private static void Again(Action action, int tries)
    {
        for (var i = 1; ; i++)
            try { action(); return; }
            catch (Exception ex) when (Files(ex) && i < tries) { Thread.Sleep(500); }
    }

    private static void Move(string from, string to, int tries) => Again(() => Directory.Move(from, to), tries);

    private static void Keep(string state, string kept)
    {
        if (Directory.Exists(kept)) Directory.Delete(kept, true);
        Directory.CreateDirectory(Path.Combine(kept, "secrets"));
        foreach (var name in Database.Append(AppSettings.FileName)) if (File.Exists(Path.Combine(state, name))) File.Copy(Path.Combine(state, name), Path.Combine(kept, name));
        if (Directory.Exists(Path.Combine(state, "secrets"))) foreach (var file in Directory.GetFiles(Path.Combine(state, "secrets"))) File.Copy(file, Path.Combine(kept, "secrets", Path.GetFileName(file)));
    }

    // The old version can't always read a database the new one has changed. Everything is copied next to its place first, so
    // whatever goes wrong there is always a whole database.
    private static void PutBack(string state, string kept, int tries)
    {
        const string ready = ".put-back";
        var files = Directory.GetFiles(kept).Select(Path.GetFileName).Concat(Directory.GetFiles(Path.Combine(kept, "secrets")).Select(x => Path.Combine("secrets", Path.GetFileName(x)))).ToArray();
        try
        {
            foreach (var file in files) Again(() => File.Copy(Path.Combine(kept, file!), Path.Combine(state, file + ready), overwrite: true), tries);
            // What the new version wrote last belongs to its own database only.
            foreach (var name in Database[1..]) Again(() => File.Delete(Path.Combine(state, name)), tries);
            foreach (var file in files) Again(() => File.Move(Path.Combine(state, file + ready), Path.Combine(state, file!), overwrite: true), tries);
        }
        finally { foreach (var file in files) try { File.Delete(Path.Combine(state, file + ready)); } catch (Exception ex) when (Files(ex)) { } }
    }

    private static Process[] Inside(string folder) => Process.GetProcesses().Where(one =>
    {
        try { if (one.MainModule?.FileName.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true) return true; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        one.Dispose();
        return false;
    }).ToArray();

    // Only what runs from the app's own folder: the DVR, whatever watches over it, and its ffmpeg.
    private static void End(string folder)
    {
        for (var tries = 0; tries < 60 && Inside(folder) is { Length: > 0 } left; tries++)
        {
            foreach (var one in left)
                using (one)
                    // The DVR has said goodbye already. What is left gets fifteen seconds to do the same.
                    try { if (tries >= 15) one.Kill(); } catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            Thread.Sleep(1000);
        }
    }

    private static void Start(string app, UpdatePlan plan)
    {
        File.Delete(Path.Combine(Folder(plan.State), StartedFile));
        var start = new ProcessStartInfo(Path.Combine(app, "Dvr.Host.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = app };
        foreach (var arg in plan.Args) start.ArgumentList.Add(arg);
        // One that can't even be started is one that doesn't work.
        try { Process.Start(start)?.Dispose(); } catch (System.ComponentModel.Win32Exception) { }
    }

    // It has to say that it is the new version, answer, and still do so half a minute later. A large database can take minutes to convert.
    private static bool Works(UpdatePlan plan)
    {
        var started = Path.Combine(Folder(plan.State), StartedFile);
        int good = 0, gone = 0;
        for (var until = Environment.TickCount64 + 10 * 60_000L; Environment.TickCount64 < until; Thread.Sleep(1000))
        {
            var there = Inside(plan.App); foreach (var one in there) one.Dispose();
            if (there.Length == 0) { good = 0; if (++gone >= 20) return false; continue; }
            gone = 0;
            var said = false; try { said = File.Exists(started) && File.ReadAllText(started) == plan.To; } catch (IOException) { }
            good = said && StartUp.Running(plan.Url).GetAwaiter().GetResult() ? good + 1 : 0;
            if (good >= 30) return true;
        }
        return false;
    }

    // Windows Settings shows the version the installer wrote down.
    private static void Relabel(UpdatePlan plan)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7B0C2C55-4F0E-4E0B-9C55-6E8A1B8C2F41}_is1", writable: true);
            if (key?.GetValue("InstallLocation") is string place && Path.TrimEndingDirectorySeparator(place).Equals(plan.App, StringComparison.OrdinalIgnoreCase)) key.SetValue("DisplayVersion", plan.To);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    // The helper can't remove itself. And when the PC was switched off halfway, this finds out how it ended.
    internal static void TidyUp(string state, string app, string version)
    {
        var folder = Folder(state); app = Path.TrimEndingDirectorySeparator(app);
        if (!Directory.Exists(folder)) return;
        var helpers = Inside(folder); foreach (var one in helpers) one.Dispose();
        if (helpers.Length > 0) return;
        var file = Path.Combine(folder, PlanFile);
        if (File.Exists(file) && JsonSerializer.Deserialize<UpdatePlan>(File.ReadAllText(file)) is { } plan && plan.App.Equals(app, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ResultPath(state))!);
            File.WriteAllText(ResultPath(state), JsonSerializer.Serialize(new UpdateResult(version == plan.To ? Updated : NotStarted, plan.From, plan.To, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            if (Directory.Exists(app + AppUpdate.OldEnding) && NothingLost(app + AppUpdate.OldEnding, app)) Drop(app + AppUpdate.OldEnding);
            Drop(app + AppUpdate.NewEnding);
        }
        Drop(folder);
    }

    internal static UpdateResult? Result(string state)
    {
        try { return JsonSerializer.Deserialize<UpdateResult>(File.ReadAllText(ResultPath(state))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static IEnumerable<HealthWarning> Warnings(string state, DateTimeOffset now)
    {
        if (Result(state) is { State: not Updated } result && now.ToUnixTimeMilliseconds() - result.AtMs < 7 * 86_400_000L)
            yield return new($"update-{result.AtMs}", false, result.State == RolledBack ? $"Version {result.To} didn\u2019t work on this computer, so the DVR went back to version {result.From} with everything as it was."
                : $"Version {result.To} couldn\u2019t be installed. The DVR is still on version {result.From}.");
    }
}
