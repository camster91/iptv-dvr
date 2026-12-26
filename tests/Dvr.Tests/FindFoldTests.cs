using Dvr.Host;

internal static class FindFoldTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("find-fold-native-unicode-null-and-original-lower", () =>
        {
            var root = Path.Combine(TestFolders.Scratch, "dvr-verify-find-fold-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var first = new NativeSqlite(Path.Combine(root, "first.sqlite3"));
                using var second = new NativeSqlite(Path.Combine(root, "second.sqlite3"));
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                foreach (var db in new[] { first, second })
                {
                    foreach (var pair in new[]
                    {
                        (Input: "  MiXeD ASCII  ", Expected: "mixed ascii"),
                        (Input: "\u2003ÉCOLE\u2003", Expected: "école"),
                        (Input: "école", Expected: "école"),
                        (Input: " ΩMEGA ", Expected: "ωmega"),
                        (Input: "ωmega", Expected: "ωmega"),
                        (Input: "   ", Expected: ""),
                        (Input: " A\0B ", Expected: "a\0b")
                    })
                    {
                        // Construct the embedded NUL inside SQLite: existing bind_text
                        // uses a NUL-terminated input and is outside this correction.
                        var actual = pair.Input.Contains('\0')
                            ? db.Scalar<long>("SELECT dvr_fold(' A'||char(0)||'B ')=('a'||char(0)||'b')") == 1
                            : db.Scalar<string>("SELECT dvr_fold(?)", pair.Input) == pair.Expected;
                        Require(actual, "Native dvr_fold normalization mismatch");
                    }
                    Require(db.Query("SELECT dvr_fold(NULL) AS value").Single()["value"] is null,
                        "SQL NULL must remain NULL");
                    Require(db.Scalar<string>("SELECT LOWER(?)", "ÉCOLE ΩMEGA") == "École Ωmega",
                        "Built-in SQLite LOWER must retain its original ASCII behavior");
                    Require(db.Scalar<long>("SELECT COUNT(*) FROM (SELECT dvr_fold(value) AS folded FROM (SELECT 'ÉCOLE' AS value UNION ALL SELECT 'école') GROUP BY folded)") == 1,
                        "Unicode variants must group in native SQL");
                    Require(db.Scalar<long>("SELECT INSTR(dvr_fold(?),dvr_fold(?))", " ΩMEGA ", " ωMe ") == 1,
                        "Unicode literal search must use the same native fold");
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
