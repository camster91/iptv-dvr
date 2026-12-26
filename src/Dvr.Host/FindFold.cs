using System.Runtime.InteropServices;
using System.Text;

namespace Dvr.Host;

internal static class FindFold
{
    private const int SqliteUtf8 = 1, SqliteDeterministic = 0x800, SqliteNull = 5;
    private static readonly IntPtr Transient = new(-1);
    // SQLite retains the function pointer. Root its delegate for every connection's lifetime.
    private static readonly ScalarCallback Callback = (ctx, count, args) => Invoke(ctx, count, args, Normalize);
    private static readonly ScalarCallback TitleSearch = (ctx, count, args) => Invoke(ctx, count, args, SearchTitle);

    private static readonly ScalarCallback Quality = (ctx, count, args) => Invoke(ctx, count, args,
        name => FeedQuality.Hint(name).ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static string Normalize(string value) => value.Trim().ToLowerInvariant();

    // Search accepts omitted apostrophes and both common spellings of a possessive
    // ending in s. Keep exact catalogue identity and scheduling keys unchanged.
    private static string SearchTitle(string value) => Normalize(value).Replace('’', '\'')
        .Replace("s's ", "s ", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal);

    // Guides word one show in many ways: "Blue Jays at Yankees", "MLB: Yankees vs. Blue Jays". One name inside the other
    // counts, and so do two or more words in common that are at least half of the shorter name.
    internal static bool SameShow(string one, string other)
    {
        var (a, b) = (Normalize(one), Normalize(other));
        if (a.Length == 0 || b.Length == 0) return a == b;
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)) return true;
        static HashSet<string> Words(string title) => new string(title.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w is not ("the" or "a" or "an" or "of" or "at" or "in" or "on" or "and" or "vs" or "v" or "with" or "is" or "new" or "live")).ToHashSet(StringComparer.Ordinal);
        var (left, right) = (Words(a), Words(b));
        var shared = left.Intersect(right).Count();
        return shared >= 2 && shared * 2 >= Math.Min(left.Count, right.Count);
    }

    private static readonly ScalarCallback Same = SameTitles;

    // dvr_same_show(title, title): 1 or 0.
    private static void SameTitles(IntPtr context, int count, IntPtr arguments)
    {
        try
        {
            string Text(int at) => sqlite3_value_text(Marshal.ReadIntPtr(arguments, at * IntPtr.Size)) is var text && text != IntPtr.Zero ? Marshal.PtrToStringUTF8(text) ?? "" : "";
            sqlite3_result_int(context, SameShow(Text(0), Text(1)) ? 1 : 0);
        }
        catch (Exception)
        {
            try { sqlite3_result_error_code(context, 1); }
            catch (Exception) { }
        }
    }

    internal static void Register(IntPtr connection)
    {
        var rc = sqlite3_create_function_v2(connection, "dvr_fold", 1,
            SqliteUtf8 | SqliteDeterministic, IntPtr.Zero, Callback,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (rc != 0) throw new InvalidOperationException($"sqlite-fold-register-{rc}");
        rc = sqlite3_create_function_v2(connection, "dvr_title_search", 1,
            SqliteUtf8 | SqliteDeterministic, IntPtr.Zero, TitleSearch,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (rc != 0) throw new InvalidOperationException($"sqlite-title-search-register-{rc}");
        rc = sqlite3_create_function_v2(connection, "dvr_quality", 1,
            SqliteUtf8 | SqliteDeterministic, IntPtr.Zero, Quality,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (rc != 0) throw new InvalidOperationException($"sqlite-quality-register-{rc}");
        rc = sqlite3_create_function_v2(connection, "dvr_same_show", 2,
            SqliteUtf8 | SqliteDeterministic, IntPtr.Zero, Same,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (rc != 0) throw new InvalidOperationException($"sqlite-same-show-register-{rc}");
    }

    private static void Invoke(IntPtr context, int count, IntPtr arguments, Func<string,string> normalize)
    {
        try
        {
            if (count != 1) { sqlite3_result_error_code(context, 1); return; }
            var argument = Marshal.ReadIntPtr(arguments);
            if (sqlite3_value_type(argument) == SqliteNull)
            {
                sqlite3_result_null(context);
                return;
            }
            var pointer = sqlite3_value_text(argument);
            if (pointer == IntPtr.Zero) { sqlite3_result_error_nomem(context); return; }
            var length = sqlite3_value_bytes(argument);
            var text = Marshal.PtrToStringUTF8(pointer, length) ?? string.Empty;
            // Explicit byte length preserves embedded NULs. TRANSIENT copies the
            // marshalled buffer before the native call returns, including empty text.
            var result = Encoding.UTF8.GetBytes(normalize(text) + "\0");
            sqlite3_result_text(context, result, result.Length - 1, Transient);
        }
        catch (Exception)
        {
            // Neither conversion failures nor error reporting may unwind into SQLite.
            try { sqlite3_result_error_code(context, 1); }
            catch (Exception) { }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ScalarCallback(IntPtr context, int count, IntPtr arguments);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_create_function_v2(IntPtr db,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int argumentCount, int flags,
        IntPtr application, ScalarCallback scalar, IntPtr step, IntPtr final, IntPtr destroy);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_value_type(IntPtr value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_value_text(IntPtr value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_value_bytes(IntPtr value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_result_text(IntPtr context, [In] byte[] value, int length, IntPtr destructor);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_result_null(IntPtr context);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_result_int(IntPtr context, int value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_result_error_code(IntPtr context, int code);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_result_error_nomem(IntPtr context);
}
