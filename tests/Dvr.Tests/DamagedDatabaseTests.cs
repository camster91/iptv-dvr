using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class DamagedDatabaseTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases() =>
    [
        ("damaged-database-is-replaced-by-the-last-good-copy-at-the-start", AtTheStart),
        ("damaged-database-found-at-night-is-replaced-when-nothing-records", AtNight),
        ("damaged-database-that-opens-but-cannot-start-is-replaced", HalfReadable),
        ("damaged-database-without-a-copy-is-left-alone", NoCopy)
    ];

    private static readonly DateTimeOffset Night = new(2026, 3, 4, 4, 0, 0, TimeSpan.FromHours(-5));

    // A DVR that can be stopped and started again.
    private static void WithState(Action<Func<DvrStore>, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "iptv-dvr-damage-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "state"); Directory.CreateDirectory(Path.Combine(root, "media"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Dvr:StateRoot"] = state, ["Dvr:MediaRoot"] = Path.Combine(root, "media") }).Build();
        try { check(() => new DvrStore(config), state); }
        finally { Directory.Delete(root, true); }
    }

    private static string[] Sources(DvrStore store) => store.Db.Query("SELECT id FROM sources ORDER BY id").Select(r => (string)r["id"]!).ToArray();
    private static string Database(string state) => Path.Combine(state, "dvr.sqlite3");
    private static string[] Aside(string state) => Directory.Exists(Path.Combine(state, "before-restore")) ? Directory.GetFiles(Path.Combine(state, "before-restore"), "dvr.sqlite3") : [];

    private static void AtTheStart() => WithState((open, state) =>
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var store = open())
        {
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('kept','Kept',1)");
            // On when the copy was made, over by the time it is put back.
            Job(store, "since", "c", now - 7_200_000, now - 3_600_000);
            Require(NightlyCare.Run(store, Night), "no copy made");
        }
        File.WriteAllText(Database(state), string.Concat(Enumerable.Repeat("this is not a database ", 500)));
        var broken = File.ReadAllBytes(Database(state));
        using (var store = open())
        {
            Require(Sources(store).SequenceEqual(["kept"]), "the copy wasn't put back");
            Require(Aside(state) is [var aside] && File.ReadAllBytes(aside).SequenceEqual(broken), "the damaged file wasn't kept");
            Require(NightlyCare.Warnings(store, DateTimeOffset.UtcNow).Any(w => w.Text.Contains("was damaged") && w.Text.Contains("put back")), "nobody is told");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM redo_bookings WHERE recording_id='r-since'") == 1, "a show from before is recorded again");
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('new','New',1)");
        }
        using (var store = open()) Require(Sources(store).SequenceEqual(["kept", "new"]) && Aside(state).Length == 1, "the copy was put back twice");
    });

    private static void AtNight() => WithState((open, state) =>
    {
        using (var store = open())
        {
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('kept','Kept',1)");
            Require(NightlyCare.Run(store, Night), "no copy made");
            store.Db.Execute("CREATE TABLE filler(id INTEGER PRIMARY KEY,text TEXT)");
            store.Db.Transaction(() => { for (var i = 0; i < 4000; i++) store.Db.Execute("INSERT INTO filler(text) VALUES(?)", new string('x', 500)); });
        }
        // A few bad pages in the middle: it still opens.
        using (var file = new FileStream(Database(state), FileMode.Open)) { file.Position = file.Length / 4096 / 2 * 4096; file.Write(Enumerable.Repeat((byte)0xAB, 5 * 4096).ToArray()); }
        using (var store = open())
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Require(Aside(state).Length == 0 && !DamagedDatabase.Replace(store, now), "acted without looking");
            Require(!NightlyCare.Run(store, Night.AddDays(1)), "a damaged database was called sound");
            Job(store, "on", "c", now - 60_000, now + 3_600_000, "recording");
            Require(!DamagedDatabase.Replace(store, now), "a recording would be cut off");
            store.Db.Execute("DELETE FROM jobs");
            Require(DamagedDatabase.Replace(store, now), "nothing was made ready for the next start");
        }
        using (var store = open())
        {
            Require(Sources(store).SequenceEqual(["kept"]) && Aside(state).Length == 1, "the copy wasn't put back");
            Require(NightlyCare.Run(store, Night.AddDays(2)), "still damaged");
            // Damaged again within a day: the disk is the trouble, and the owner has to look.
            store.Db.Execute("UPDATE database_care SET error='damaged'");
            Require(!DamagedDatabase.Replace(store, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), "replaced over and over");
        }
    });

    private static void HalfReadable() => WithState((open, state) =>
    {
        long page;
        using (var store = open())
        {
            store.Db.Execute("INSERT INTO sources(id,name,enabled) VALUES('kept','Kept',1)");
            Require(NightlyCare.Run(store, Night), "no copy made");
            page = store.Db.Scalar<long>("SELECT rootpage FROM sqlite_master WHERE name='weekly_note_state'");
        }
        using (var file = new FileStream(Database(state), FileMode.Open)) { file.Position = (page - 1) * 4096; file.Write(Enumerable.Repeat((byte)0xAB, 4096).ToArray()); }
        using (var store = open()) Require(Sources(store).SequenceEqual(["kept"]) && Aside(state).Length == 1, "the copy wasn't put back");
    });

    private static void NoCopy() => WithState((open, state) =>
    {
        using (open()) { }
        File.WriteAllText(Database(state), string.Concat(Enumerable.Repeat("this is not a database ", 500)));
        var broken = File.ReadAllBytes(Database(state));
        try { using var store = open(); Require(false, "started with an empty database, as if nothing had been there"); }
        catch (NativeSqliteException) { }
        Require(File.ReadAllBytes(Database(state)).SequenceEqual(broken) && Aside(state).Length == 0, "the damaged file was moved with nothing to put in its place");
    });
}
