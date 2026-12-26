using System.Runtime.InteropServices;

namespace Dvr.Host;

internal sealed class NativeSqliteException(string message) : InvalidOperationException(message)
{
    // The file itself is damaged (11) or no database at all (26), as opposed to busy, full or out of reach.
    internal bool Damaged => System.Text.RegularExpressions.Regex.Match(Message, @"\Asqlite-(?:open-)?(\d+)") is { Success: true } code && (int.Parse(code.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) & 255) is 11 or 26;
}

internal sealed class NativeSqlite : IDisposable
{
    private const int Ok = 0, Row = 100, Done = 101;
    private readonly object gate = new();
    private IntPtr db;
    private long steps;
    // Statements ready to run again. A guide update runs the same few hundreds of thousands of times.
    private const int MostKept = 128;
    private readonly Dictionary<string, IntPtr> kept = new(StringComparer.Ordinal);

    // Goes up with every statement. A long update keeps others waiting, but as long as this moves nothing is stuck.
    internal long Steps => Interlocked.Read(ref steps);

    // Reading goes on while something else is being saved. A big guide update takes many seconds, and with one connection
    // for everything even signing in had to wait for it. Readers see the database as it was before the save, until it is done.
    private const int MostReaders = 4;
    private readonly string path;
    private readonly bool readOnly;
    private readonly Stack<NativeSqlite> idle = new();
    private readonly SemaphoreSlim free = new(MostReaders, MostReaders);
    [ThreadStatic] private static (NativeSqlite Owner, NativeSqlite Reader)? reading;
    private bool closed;
    // Saved changes are first kept in a side file. Moving them into the database can take longer than the save itself, so
    // that happens on a connection of its own, while everything else goes on.
    private const int MovePages = 1000;
    private readonly WalCallback? onSaved;
    private readonly object moveGate = new();
    private Task moving = Task.CompletedTask;
    private bool moveAgain;

    public NativeSqlite(string path) : this(path, false) { }

    private NativeSqlite(string path, bool readOnly)
    {
        this.path = path; this.readOnly = readOnly;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var rc = sqlite3_open_v2(path, out db, 0x00000002 | (readOnly ? 0 : 0x00000004), null);
        try
        {
            if (rc != Ok) throw new NativeSqliteException($"sqlite-open-{rc}");
            FindFold.Register(db);
            if (readOnly)
            {
                Execute("PRAGMA busy_timeout=5000; PRAGMA query_only=ON; PRAGMA cache_size=-32768; PRAGMA mmap_size=2147418112;");
                return;
            }
            Execute("PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;");
            // Room for up to 256 MB, taken only when used. The default of 2 MB made a big guide update hold the database for minutes.
            Execute("PRAGMA cache_size=-262144;");
            // A big guide update left its working file at full size, hundreds of MB, for as long as the DVR ran.
            Execute("PRAGMA journal_size_limit=67108864;");
            onSaved = (_, _, _, pages) => { if (pages >= MovePages) MoveSoon(); return Ok; };
            sqlite3_wal_hook(db, onSaved, IntPtr.Zero);
        }
        catch
        {
            if (db != IntPtr.Zero) { sqlite3_close_v2(db); db = IntPtr.Zero; }
            throw;
        }
    }

    // Runs a group of reads that belong together, without waiting for anyone who is saving. Nothing can be changed in it.
    // Inside a save it simply is part of that save, and sees what was changed so far.
    public T Read<T>(Func<T> action)
    {
        if (reading is { } outer && outer.Owner == this || Monitor.IsEntered(gate) && IsInTransaction) return action();
        var before = reading;
        var reader = Borrow();
        try
        {
            reader.Execute("BEGIN");
            reading = (this, reader);
            try { return action(); }
            finally { reading = before; reader.Execute("ROLLBACK"); }
        }
        finally { Return(reader); }
    }

    private NativeSqlite? Reader => reading is { } r && r.Owner == this ? r.Reader : null;

    private NativeSqlite Borrow()
    {
        free.Wait();
        try
        {
            lock (idle)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (idle.TryPop(out var ready)) return ready;
            }
            return new NativeSqlite(path, true);
        }
        catch { free.Release(); throw; }
    }

    private void Return(NativeSqlite reader)
    {
        lock (idle) { if (closed) reader.Dispose(); else idle.Push(reader); }
        free.Release();
    }

    // A single question doesn't have to wait for a save either. Answers about the running connection itself do.
    private bool Elsewhere(string sql, out NativeSqlite reader)
    {
        reader = this;
        if (readOnly) return false;
        if (Reader is { } mine) { reader = mine; return false; }
        if (Monitor.TryEnter(gate)) { Monitor.Exit(gate); return false; }
        var text = sql.AsSpan().TrimStart();
        if (!text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("WITH", StringComparison.OrdinalIgnoreCase)
            || sql.Contains("temp.", StringComparison.OrdinalIgnoreCase) || sql.Contains("changes()", StringComparison.OrdinalIgnoreCase)) return false;
        reader = Borrow();
        return true;
    }

    // Asks the main connection itself, so it only answers when that isn't stuck.
    internal void Ping() { lock (gate) { using var statement = Prepare("SELECT 1", []); sqlite3_step(statement.Handle); } }

    // For small things that can just as well happen next time.
    internal bool TryExecute(string sql, params object?[] args)
    {
        if (Reader is not null || !Monitor.TryEnter(gate)) return false;
        try { Execute(sql, args); return true; }
        finally { Monitor.Exit(gate); }
    }

    private void MoveSoon()
    {
        lock (moveGate)
        {
            if (!moving.IsCompleted) { moveAgain = true; return; }
            moving = Task.Run(Move);
        }
    }

    private void Move()
    {
        while (true)
        {
            try { using var mover = new NativeSqlite(path, true); mover.Execute("PRAGMA query_only=OFF; PRAGMA wal_checkpoint(PASSIVE)"); }
            catch (NativeSqliteException) { } // Tried again after the next save.
            lock (moveGate)
            {
                if (!moveAgain) { moving = Task.CompletedTask; return; }
                moveAgain = false;
            }
        }
    }

    public int Execute(string sql, params object?[] args)
    {
        if (Reader is not null) throw new InvalidOperationException("database-read-only-here");
        lock (gate)
        {
            if (args.Length == 0)
            {
                var exec = sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error);
                if (exec != Ok)
                {
                    var message = error == IntPtr.Zero ? Ptr(sqlite3_errmsg(db)) : Ptr(error);
                    if (error != IntPtr.Zero) sqlite3_free(error);
                    throw new NativeSqliteException($"sqlite-{exec}:{message}");
                }
                return sqlite3_changes(db);
            }
            using var statement = Prepare(sql, args);
            var rc = sqlite3_step(statement.Handle);
            if (rc != Done && rc != Row) Throw(rc);
            return sqlite3_changes(db);
        }
    }

    public T? Scalar<T>(string sql, params object?[] args)
    {
        if (Elsewhere(sql, out var reader)) try { return reader.Scalar<T>(sql, args); } finally { Return(reader); }
        if (reader != this) return reader.Scalar<T>(sql, args);
        lock (gate)
        {
            using var statement = Prepare(sql, args);
            var rc = sqlite3_step(statement.Handle);
            if (rc == Done) return default;
            if (rc != Row) Throw(rc);
            var value = Read(statement.Handle, 0);
            if (value is null) return default;
            return (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> Query(string sql, params object?[] args)
    {
        if (Elsewhere(sql, out var reader)) try { return reader.Query(sql, args); } finally { Return(reader); }
        if (reader != this) return reader.Query(sql, args);
        lock (gate)
        {
            using var statement = Prepare(sql, args);
            var result = new List<IReadOnlyDictionary<string, object?>>();
            while (true)
            {
                var rc = sqlite3_step(statement.Handle);
                if (rc == Done) break;
                if (rc != Row) Throw(rc);
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < sqlite3_column_count(statement.Handle); i++)
                    row[Ptr(sqlite3_column_name(statement.Handle, i))] = Read(statement.Handle, i);
                result.Add(row);
            }
            return result;
        }
    }

    public void Transaction(Action action)
    {
        lock (gate)
        {
            Execute("BEGIN IMMEDIATE");
            try { action(); Execute("COMMIT"); }
            catch { try { Execute("ROLLBACK"); } catch { } throw; }
        }
    }

    public T Transaction<T>(Func<T> action)
    {
        lock (gate)
        {
            Execute("BEGIN IMMEDIATE");
            try { var result = action(); Execute("COMMIT"); return result; }
            catch { try { Execute("ROLLBACK"); } catch { } throw; }
        }
    }

    internal bool IsInTransaction
    {
        get { if (Reader is not null) return true; lock (gate) return sqlite3_get_autocommit(db) == 0; }
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_get_autocommit(IntPtr db);

    private Statement Prepare(string sql, object?[] args)
    {
        Interlocked.Increment(ref steps);
        int rc;
        // Taken out while in use, so the same text inside itself simply gets a second one.
        if (!kept.Remove(sql, out var stmt))
        {
            rc = sqlite3_prepare_v2(db, sql, -1, out stmt, IntPtr.Zero);
            if (rc != Ok) Throw(rc);
        }
        var statement = new Statement(this, sql, stmt);
        for (var i = 0; i < args.Length; i++)
        {
            rc = args[i] switch
            {
                null => sqlite3_bind_null(stmt, i + 1),
                int v => sqlite3_bind_int64(stmt, i + 1, v),
                long v => sqlite3_bind_int64(stmt, i + 1, v),
                bool v => sqlite3_bind_int64(stmt, i + 1, v ? 1 : 0),
                DateTimeOffset v => sqlite3_bind_int64(stmt, i + 1, v.ToUnixTimeMilliseconds()),
                _ => sqlite3_bind_text(stmt, i + 1, Convert.ToString(args[i], System.Globalization.CultureInfo.InvariantCulture)!, -1, new IntPtr(-1))
            };
            if (rc != Ok) { statement.Dispose(); Throw(rc); }
        }
        return statement;
    }

    private static object? Read(IntPtr stmt, int i) => sqlite3_column_type(stmt, i) switch
    {
        1 => sqlite3_column_int64(stmt, i),
        2 => sqlite3_column_double(stmt, i),
        3 => Ptr(sqlite3_column_text(stmt, i)),
        5 => null,
        _ => Ptr(sqlite3_column_text(stmt, i))
    };

    private void Throw(int rc) => throw new NativeSqliteException($"sqlite-{rc}:{Ptr(sqlite3_errmsg(db))}");
    private static string Ptr(IntPtr value) => Marshal.PtrToStringUTF8(value) ?? string.Empty;
    public void Dispose()
    {
        lock (idle)
        {
            closed = true;
            while (idle.TryPop(out var reader)) reader.Dispose();
        }
        Task last; lock (moveGate) { moveAgain = false; last = moving; }
        last.Wait();
        lock (gate)
        {
            foreach (var statement in kept.Values) sqlite3_finalize(statement);
            kept.Clear();
            if (db != IntPtr.Zero) { sqlite3_close_v2(db); db = IntPtr.Zero; }
        }
    }

    private void Keep(string sql, IntPtr statement)
    {
        // Resetting ends the read it was doing; clearing lets go of the values it was given.
        sqlite3_reset(statement);
        sqlite3_clear_bindings(statement);
        if (kept.Count >= MostKept)
        {
            foreach (var old in kept.Values) sqlite3_finalize(old);
            kept.Clear();
        }
        if (!kept.TryAdd(sql, statement)) sqlite3_finalize(statement);
    }

    private sealed class Statement(NativeSqlite owner, string sql, IntPtr handle) : IDisposable
    {
        public IntPtr Handle { get; } = handle;
        public void Dispose() => owner.Keep(sql, Handle);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int WalCallback(IntPtr context, IntPtr db, IntPtr name, int pages);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_wal_hook(IntPtr db, WalCallback callback, IntPtr context);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db, int flags, [MarshalAs(UnmanagedType.LPUTF8Str)] string? zvfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int nByte, out IntPtr stmt, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_reset(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_clear_bindings(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_null(IntPtr stmt, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_text(IntPtr stmt, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int length, IntPtr destructor);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_name(IntPtr stmt, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_type(IntPtr stmt, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(IntPtr stmt, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern double sqlite3_column_double(IntPtr stmt, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_text(IntPtr stmt, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_changes(IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr callbackArg, out IntPtr errorMessage);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_free(IntPtr memory);
}
