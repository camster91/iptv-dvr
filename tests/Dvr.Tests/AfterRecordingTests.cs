using Dvr.Host;
using static R43Fixture;

internal static class AfterRecordingTests
{
    internal static IEnumerable<(string, Action)> Cases() =>
    [
        ("clock-learns-a-steady-late-station", LateStation),
        ("clock-ignores-breaks-at-the-same-minute", SameBreak),
        ("clock-lengthens-a-booking-once", Lengthens),
        ("check-flags-a-different-show-and-a-short-one", Flags),
        ("check-hears-another-show", Hears),
        ("redo-books-only-the-same-episode", SameEpisode),
        ("redo-uses-the-west-station-when-there-is-no-episode-number", Sisters),
        ("sister-stations-are-told-by-name", SisterNames),
        ("redo-stops-after-three-tries", Stops),
    ];

    private const int Pad = 600;

    // Half-hour show recorded with ten minutes either side, breaks scattered, the show itself running `late` seconds late.
    private static ShowClock.Sample Shifted(int n, double late) => new(n % 2 == 0 ? "a" : "b", 1800 + 2 * Pad, Pad, Pad + 1800,
        [(0, Pad + late - 90), (Pad + late, Pad + late + 300 + 71 * n), (Pad + late + 420 + 71 * n, Pad + late + 1800), (Pad + late + 1890, 1800 + 2 * Pad)]);

    private static void LateStation()
    {
        foreach (var late in new[] { 240, -180 })
        {
            var found = ShowClock.Offset(Enumerable.Range(0, 5).Select(n => Shifted(n, late + n % 3)).ToArray());
            Require(found is { } x && Math.Abs(x - late) <= 3, $"expected {late}, got {found}");
        }
        Require(ShowClock.Offset(Enumerable.Range(0, 5).Select(n => Shifted(n, 5)).ToArray()) is null, "an on-time station was shifted");
        Require(ShowClock.Offset(Enumerable.Range(0, 3).Select(n => Shifted(n, 240)).ToArray()) is null, "three recordings were enough");
        Require(ShowClock.Offset(Enumerable.Range(0, 8).Select(n => Shifted(n, n * 97 - 300)).ToArray()) is null, "scattered shifts were believed");
    }

    // No extra time around the show, and every episode breaks at minute eight: the end can't agree, so nothing is learned.
    private static void SameBreak() => Require(ShowClock.Offset(Enumerable.Range(0, 10).Select(n =>
        new ShowClock.Sample(n % 2 == 0 ? "a" : "b", 1800 + 2 * Pad, Pad, Pad + 1800, [(0, Pad + 300), (Pad + 480, 1800 + 2 * Pad)])).ToArray()) is null, "a regular break was taken for the start");

    private static string Book(DvrStore store, string channel, string airing) => store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, channel, airing));

    private static string Programme(DvrStore store, string channel, string title) => Book(store, channel,
        store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE title=? AND current=1 ORDER BY start_ms LIMIT 1", title)!);

    private static void Lengthens() => StreamBoardTests.Limit(1, () => WithStore((store, now) =>
    {
        SeedSource(store, "s", "P", [("c", "k", "Station")], [("k", "Late Show", 60, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
        var p = Programme(store, "c", "Late Show");
        long start = now + 3_600_000, end = start + 1_800_000;
        Job(store, "1", "c", start, end, programme: p, title: "Late Show");
        store.Db.Execute("INSERT INTO station_clocks VALUES('s','k',240,6,?)", now);
        store.Db.Execute("INSERT INTO helper_settings VALUES('clock',0)");
        Require(ShowClock.Apply(store, now) == 0, "it ran while switched off");
        store.Db.Execute("UPDATE helper_settings SET enabled=1");
        Require(ShowClock.Apply(store, now) == 1 && ShowClock.Apply(store, now) == 0, "not lengthened exactly once");
        Require(store.Db.Scalar<long>("SELECT end_ms FROM jobs") == end + 240_000 && store.Db.Scalar<long>("SELECT start_ms FROM jobs") == start, "wrong end moved");
        // An early station moves the start instead; a full schedule leaves the booking alone.
        store.Db.Execute("DELETE FROM clock_bookings"); store.Db.Execute("UPDATE station_clocks SET offset_seconds=-120");
        Job(store, "2", "c", start - 600_000, start - 1000);
        store.Db.Execute("INSERT INTO clock_bookings VALUES('2',0,?)", now);
        Require(ShowClock.Apply(store, now) == 0, "it crowded out another show");
        store.Db.Execute("UPDATE jobs SET state='cancelled' WHERE id='2'");
        Require(ShowClock.Apply(store, now) == 1 && store.Db.Scalar<long>("SELECT start_ms FROM jobs WHERE id='1'") == start - 120_000, "early station not followed");
    }));

    private static void Segments(DvrStore store, string recording, double seconds) => store.Db.Execute(
        "INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length) VALUES(?,?,0,0,?,?,0,1000)", "s" + recording, recording, recording, seconds);

    private static void Done(DvrStore store, string id, string programme, string title, long start, long end, double seconds, string state, long now)
    {
        Job(store, id, "c", start, end, state, programme, title);
        store.Db.Execute("UPDATE jobs SET created_ms=0 WHERE id=?", id);
        store.Db.Execute("UPDATE recordings SET has_media=?,finished_ms=? WHERE job_id=?", seconds > 0 ? 1 : 0, now - 120_000, id);
        if (seconds > 0) Segments(store, "r-" + id, seconds);
    }

    private static void Flags() => WithStore((store, now) =>
    {
        SeedSource(store, "s", "P", [("c", "k", "Station")], [("k", "Hockey: Leafs at Habs", -40, 30, null), ("k", "News", -80, 30, null), ("k", "Cooking", -120, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
        void Past(string id, string booked, int minutes, double seconds)
        {
            store.Db.Execute("DELETE FROM programmes WHERE title=?", booked);
            store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,identity,category) VALUES(?,?,?,?,?,'titleOnly','tv')", "p" + id, "c", booked, now + minutes * 60_000L, now + (minutes + 30) * 60_000L);
            Done(store, id, "p" + id, booked, now + minutes * 60_000L, now + (minutes + 30) * 60_000L, seconds, "complete", now);
        }
        Past("ok", "Hockey", -40, 1790); Past("other", "Quiz Night", -80, 1790); Past("short", "Cooking", -120, 900);
        ShowCheck.Run(store, now, default);
        string? Code(string id) => store.Db.Scalar<string>("SELECT code FROM recording_checks WHERE recording_id=?", "r-" + id);
        Require(Code("ok") is null, "a fine recording was flagged"); Require(Code("other") == ShowCheck.OtherShow, "another show was missed");
        Require(Code("short") == ShowCheck.Short, "half a show was missed");
        ShowCheck.Dismiss(store, "r-other"); ShowCheck.Run(store, now, default);
        Require(System.Text.Json.JsonSerializer.Serialize(ShowCheck.Report(store)).Split("recordingId").Length == 2, "a dismissed flag came back");
    });

    private static void Hears() => WithStore((store, now) =>
    {
        uint[] Noise(int seed, int frames) { var r = new Random(seed); return Enumerable.Range(0, frames).Select(_ => (uint)r.NextInt64(1L << 32)).ToArray(); }
        void Known(string id, string title, int theme)
        {
            store.Db.Execute("INSERT INTO recordings(id,job_id,title,status,has_media,finished_ms) VALUES(?,?,?,'complete',1,?)", id, "j" + id, title, now);
            CommercialHistory.Save(store, id, title, 120, 0, [(0, 120)], [.. Noise(id.GetHashCode(StringComparison.Ordinal) & 0xffff | 0x10000, 1000), .. Noise(theme, 500), .. Noise(id[^1] * 977 + theme, 1500)], now);
        }
        for (var i = 0; i < 3; i++) { Known("a" + i, "Alpha", 1); Known("b" + i, "Beta", 2); }
        Known("x9", "Alpha", 2); Known("y8", "Alpha", 1);
        foreach (var id in new[] { "x9", "y8" }) store.Db.Execute("INSERT INTO recording_checks(recording_id,checked_ms) VALUES(?,?)", id, now);
        ShowCheck.Run(store, now, default); ShowCheck.Run(store, now, default);
        Require(store.Db.Scalar<string>("SELECT detail FROM recording_checks WHERE recording_id='x9'") == "Beta", "the other show was not heard");
        Require(store.Db.Scalar<string>("SELECT code FROM recording_checks WHERE recording_id='y8'") is null, "the right show was flagged");
    });

    private static void SameEpisode() => WithStore((store, now) =>
    {
        SeedSource(store, "s", "P", [("c", "k", "Station")], [("k", "Drama", -60, 30, "ep1"), ("k", "Drama", 60, 30, "ep2"), ("k", "Drama", 600, 30, "ep1"), ("k", "Talk", -120, 30, null), ("k", "Talk", 120, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
        string At(string title, int minutes) => store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE title=? AND start_ms=?", title, now + minutes * 60_000L)!;
        Done(store, "1", Book(store, "c", At("Drama", -60)), "Drama", now - 3_600_000, now - 1_800_000, 0, "failed", now);
        Done(store, "2", Book(store, "c", At("Talk", -120)), "Talk", now - 7_200_000, now - 5_400_000, 0, "failed", now);
        Require(Redo.Wanting(store, now).Count == 2, "failed recordings not picked up");
        Require(Redo.Next(store, "r-1", now) == At("Drama", 600), "not the same episode");
        Require(Redo.Next(store, "r-2", now) is null, "an unnumbered show was guessed");
        Job(store, "3", "c", now + 36_000_000, now + 37_800_000, programme: Book(store, "c", At("Drama", 600)), title: "Drama");
        Require(Redo.Next(store, "r-1", now) is null, "booked twice");
    });

    private static void SisterNames()
    {
        foreach (var (one, other, hours) in new (string, string, int?)[] { ("US: AMC East", "US: AMC West", 3), ("US: AMC HD", "US: AMC West HD", 3), ("ITV", "ITV +1", 1), ("ITV+1", "ITV +2", 1), ("USA East", "USA Pacific", 3),
            ("US: AMC West", "US: AMC East", null), ("AMC", "AMC", null), ("AMC East", "TNT West", null), ("Sky News", "Sky Sports +1", null), ("East", "West", null) })
            Require(SisterStations.HoursLater(one, other) == hours, $"{one} / {other}: {SisterStations.HoursLater(one, other)}");
    }

    private static void Sisters() => WithStore((store, now) =>
    {
        // Two cases in a row, no episode numbers. West shows them three hours later, and an old one in between.
        SeedSource(store, "s", "P", [("e", "e", "Court East"), ("w", "w", "Court West"), ("x", "x", "Other West")],
            [("e", "Judge", -60, 30, null), ("e", "Judge", -30, 30, null), ("w", "Judge", 90, 30, null), ("w", "Judge", 120, 30, null), ("w", "Judge", 150, 30, null), ("x", "Judge", 121, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
        string At(int minutes) => store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE start_ms=?", now + minutes * 60_000L)!;
        Done(store, "1", Book(store, "e", At(-60)), "Judge", now - 3_600_000, now - 1_800_000, 0, "failed", now);
        Require(Redo.Next(store, "r-1", now) == At(120), "not the same case");
        Require(ClashFixer.Find(store, At(-30), 0, 0, now).Single().AiringId == At(150), "a clash was not moved to the west station");
        store.Db.Execute("UPDATE guide_airings SET subtitle='Smith' WHERE id=?", At(-60));
        store.Db.Execute("UPDATE guide_airings SET subtitle='Jones' WHERE id=?", At(120));
        Require(Redo.Next(store, "r-1", now) is null, "another case was booked");
    });

    private static void Stops() => WithStore((store, now) =>
    {
        for (var i = 1; i <= 4; i++) Job(store, i.ToString(), "c", now - 1000, now, "failed");
        for (var i = 1; i <= 3; i++) store.Db.Execute("INSERT INTO redo_bookings VALUES(?,?,?)", "r-" + i, (i + 1).ToString(), now);
        Require(Redo.Tries(store, "r-1") == 0 && Redo.Tries(store, "r-3") == 2 && Redo.Tries(store, "r-4") == 3, "tries counted wrong");
    });
}
