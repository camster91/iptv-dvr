using Dvr.Host;
using static R43Fixture;

internal static class BeforeUpdateTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("update-keeps-the-database-from-just-before", () => WithStore((store, _) =>
        {
            var copy = Path.Combine(store.StateRoot, "backups", "update", "before-update.sqlite3");
            string Holds() { using var db = new NativeSqlite(copy); return db.Scalar<string>("SELECT word FROM marker")!; }
            void Say(string word) => store.Db.Execute("UPDATE marker SET word=?", word);
            store.Db.Execute("CREATE TABLE marker(word TEXT)");
            store.Db.Execute("INSERT INTO marker VALUES('one')");
            BeforeUpdate.Copy(store.StateRoot, "1"); Require(Holds() == "one", "no copy");
            Say("two");
            BeforeUpdate.Copy(store.StateRoot, "1"); Require(Holds() == "one", "a normal start replaced the copy");
            BeforeUpdate.Copy(store.StateRoot, "2"); Require(Holds() == "two", "an update made no new copy");
            Require(!File.Exists(Path.Combine(store.StateRoot, "backups", "update", "before-update.part")), "leftovers");
        }));
    }
}
