using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class BookingLimitsTests
{
    private const long H = 3_600_000;

    internal static void WithLimit(int limit, Action check)
    {
        static void Set(int value) => IngestPolicy.Configure(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { { "Dvr:MaxConcurrentIngests", value.ToString() } }).Build());
        Set(limit);
        try { check(); } finally { Set(1); }
    }

    internal static void WithCourtLimit(Action check) => WithLimit(4, () =>
    {
        BookingLimits.Configure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { { "Dvr:MaxCourtShows", "2" } }).Build());
        try { check(); } finally { BookingLimits.Configure(new ConfigurationBuilder().Build()); }
    });

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("limits-default-is-one-when-not-set", () =>
        {
            Require(IngestPolicy.Resolve(null) == 1, "an unset limit should allow one");
            Require(IngestPolicy.Resolve(2) == 2, "an explicit setting must win");
            Require(IngestPolicy.Resolve(99) == IngestPolicy.Most && IngestPolicy.Resolve(0) == 1, "out-of-range settings");
        });
        yield return ("limits-court-shows-are-recognised-by-title", () =>
        {
            foreach (var title in new[] { "Judge Fixture", "The Example's Court", "The Example’s Court", "Sample Court", "Supreme Justice", "Relative Justice",
                "Court Fixture", "Equal Justice", "Justice for All With Judge Sample", "LIVE: Judge Fixture" })
                Require(BookingLimits.IsCourtShow(title), title + " should count as a court show");
            foreach (var title in new[] { "Night Court", "Judge Dredd", "News at 6", "Courting Disaster", "Justice League", "Wimbledon: Centre Court", "", "Hockey Night in Canada" })
                Require(!BookingLimits.IsCourtShow(title), title + " should not count as a court show");
        });
        yield return ("limits-four-at-once-fifth-refused", () => WithLimit(4, () => WithStore((store, now) =>
        {
            for (var i = 0; i < 3; i++) Job(store, "j" + i, "c", now + H, now + 2 * H);
            Require(BookingLimits.Conflict(store.Db, "News", now + H, now + 2 * H) is null, "a fourth show should fit");
            Job(store, "j3", "c", now + H, now + 2 * H);
            Require(BookingLimits.Conflict(store.Db, "News", now + H, now + 2 * H) == BookingLimits.TooMany, "a fifth show should be refused");
            Require(BookingLimits.Conflict(store.Db, "News", now + 2 * H, now + 3 * H) is null, "back-to-back is not an overlap");
        })));
        yield return ("limits-count-shows-at-the-same-moment-not-in-total", () => WithLimit(2, () => WithStore((store, now) =>
        {
            // Three short shows in a row never overlap each other, so a long one alongside only makes two at once.
            for (var i = 0; i < 3; i++) Job(store, "j" + i, "c", now + (i + 1) * H, now + (i + 2) * H);
            Require(BookingLimits.Conflict(store.Db, "Long film", now + H, now + 4 * H) is null, "a long show beside back-to-back shows should fit");
        })));
        yield return ("limits-only-two-court-shows-overlap", () => WithCourtLimit(() => WithStore((store, now) =>
        {
            Job(store, "a", "c", now + H, now + 2 * H, title: "Judge Fixture");
            Require(BookingLimits.Conflict(store.Db, "Example Court", now + H, now + 2 * H) is null, "a second court show should fit");
            Job(store, "b", "c", now + H, now + 2 * H, title: "Example Court");
            Require(BookingLimits.Conflict(store.Db, "Sample Court", now + H, now + 2 * H) == BookingLimits.TooManyCourt, "a third court show should be refused");
            Require(BookingLimits.Conflict(store.Db, "News", now + H, now + 2 * H) is null, "another kind of show still fits");
            Require(BookingLimits.Conflict(store.Db, "Sample Court", now + 2 * H, now + 3 * H) is null, "a later court show still fits");
        })));
        yield return ("limits-court-shows-are-only-limited-when-asked", () => WithLimit(4, () => WithStore((store, now) =>
        {
            for (var i = 0; i < 3; i++) Job(store, "j" + i, "c", now + H, now + 2 * H, title: "Judge Fixture");
            Require(BookingLimits.Conflict(store.Db, "Example Court", now + H, now + 2 * H) is null, "refused without a court limit");
        })));
        yield return ("limits-outlook-flags-three-court-shows", () => WithCourtLimit(() =>
        {
            OutlookJob[] three = [new("a", "Judge Fixture", 0, H), new("b", "Example Court", 0, H), new("c", "Sample Court", 0, H)];
            Require(ScheduleOutlook.Clashes(three, 4)[0].Level == "court", "three court shows at once should be flagged");
            Require(ScheduleOutlook.Clashes(three.Take(2), 4)[0].Level == "overlap", "two court shows are fine");
        }));
        yield return ("limits-readiness-allows-overlap-then-names-the-court-limit", () => WithCourtLimit(() => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            SeedSource(store, "s", "Provider", [("f", "g", "One"), ("k", "h", "Two"), ("m", "i", "Three")],
                [("g", "Judge Fixture", 60, 30, null), ("h", "Example Court", 60, 30, null), ("i", "Sample Court", 60, 30, null)], at);
            Job(store, "a", "f", now + H, now + H + H / 2, title: "Judge Fixture");
            var readiness = new RecordingReadinessService(store, new FindService(store), new ReadOnlyStorageObservation(store));
            List<string> Blockers(string title, string feed)
            {
                var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings WHERE title=?", title)!;
                return readiness.Review(new RecordingReadinessRequest(airing, feed, 0, 0, true, true, false), default).Blockers.ToList();
            }
            Require(!Blockers("Example Court", "k").Any(b => b is BookingLimits.TooMany or BookingLimits.TooManyCourt), "the second overlapping show was refused");
            Job(store, "b", "k", now + H, now + H + H / 2, title: "Example Court");
            Require(Blockers("Sample Court", "m").Contains(BookingLimits.TooManyCourt), "the third court show was not refused");
        })));
        yield return ("limits-dvr-starts-after-a-crash-with-two-recordings-running", () => WithLimit(4, () => WithStore((store, now) =>
        {
            void Crash() => store.Db.Execute("INSERT INTO ingest_leases(id,job_id,fence,state,acquired_ms) VALUES('l1','j1',1,'active',1),('l2','j2',2,'active',1)");
            Crash();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { { "Dvr:StateRoot", store.StateRoot }, { "Dvr:MediaRoot", store.MediaRoot } }).Build();
            var root = store.StateRoot;
            store.Dispose();
            using (var again = new DvrStore(config)) Require(again.Db.Scalar<long>("SELECT COUNT(*) FROM ingest_leases WHERE state='active'") == 2, "leases lost");
            // Also when the limit was turned down to one in between.
            WithLimit(1, () => { using var single = new DvrStore(config); });
        })));
        yield return ("limits-same-airing-is-not-booked-twice", () => WithLimit(4, () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "Provider", [("f", "g", "TSN"), ("k", "g", "TSN HD")], [("g", "The Game", 60, 30, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            var airing = store.Db.Scalar<string>("SELECT id FROM guide_airings")!;
            Job(store, "a", "f", now + H, now + H + H / 2, title: "The Game");
            var programme = store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, "f", airing));
            store.Db.Execute("UPDATE jobs SET programme_id=? WHERE id='a'", programme);
            var readiness = new RecordingReadinessService(store, new FindService(store), new ReadOnlyStorageObservation(store));
            bool Refused(string feed) => readiness.Review(new RecordingReadinessRequest(airing, feed, 0, 0, true, true, false), default).Blockers.Contains("airing-already-booked");
            Require(Refused("k") && Refused("f"), "the same airing could be recorded twice");
            store.Db.Execute("UPDATE jobs SET state='cancelled' WHERE id='a'");
            Require(!Refused("k"), "a cancelled booking still blocks another feed");
        })));
        yield return ("limits-same-episode-on-two-stations-is-not-booked-twice", () => WithLimit(4, () => WithStore((store, now) =>
        {
            (string Guide, string Title, int Start, int Length, string? Episode)[] shows =
            [
                ("a", "Case Files", 60, 30, "dd_progid:EP1"), ("b", "Case Files", 60, 30, "dd_progid:EP1"), ("c", "Case Files", 60, 30, "dd_progid:EP2"), ("d", "Case Files", 180, 30, "dd_progid:EP1"),
                ("e", "Case Files", 60, 30, null), ("g", "Case Files", 60, 30, "xmltv_ns:0.4."), ("h", "Other Files", 60, 30, "dd_progid:EP1"),
                ("i", "Judge Fixture", 60, 30, null), ("j", "Judge Fixture", 60, 30, null), ("k", "Judge Fixture", 60, 30, null)
            ];
            SeedSource(store, "s", "Provider", shows.Select(x => ("f" + x.Guide, x.Guide, "Station " + x.Guide)).ToArray(), shows, DateTimeOffset.FromUnixTimeMilliseconds(now));
            string Airing(string guide) => store.Db.Scalar<string>("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.guide_key=?", guide)!;
            void Details(string guide, string change, params object?[] values) => Require(store.Db.Execute("UPDATE guide_airings SET " + change + " WHERE id=?", [.. values, Airing(guide)]) == 1, guide + " not changed");
            foreach (var guide in new[] { "a", "g" }) Details(guide, "season_number=1,episode_number=5");
            Details("i", "subtitle='The Lost Dog'");
            Details("j", "subtitle='The lost dog'");
            void Book(string guide)
            {
                store.Db.Execute("UPDATE channels SET enabled=1 WHERE id=?", "f" + guide);
                var programme = store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, "f" + guide, Airing(guide)));
                Job(store, "job-" + guide, "f" + guide, now + H, now + H + H / 2, programme: programme);
            }
            bool Booked(string guide) => BookingLimits.Booked(store.Db, Airing(guide));
            Book("a");
            Require(Booked("b"), "the same episode at the same time on another station could be recorded twice");
            Require(Booked("g"), "the same episode number from a guide with other IDs could be recorded twice");
            Require(!Booked("c"), "another episode was refused");
            Require(!Booked("d"), "a later showing was refused");
            Require(!Booked("e") && !Booked("h"), "a show that may be another one was refused");
            Book("i");
            Require(Booked("j"), "the same named episode could be recorded twice");
            Require(!Booked("k"), "a court show without details was refused as a double");
            store.Db.Execute("UPDATE jobs SET state='cancelled'");
            Require(!Booked("b") && !Booked("j"), "a cancelled booking still blocks another station");
        })));
        yield return ("limits-same-film-on-two-stations-is-not-booked-twice", () => WithLimit(4, () => WithStore((store, now) =>
        {
            SeedSource(store, "s", "Provider", [("f", "g", "One"), ("k", "h", "Two")], [("g", "The Heist", 60, 120, null), ("h", "The Heist", 60, 125, null)], DateTimeOffset.FromUnixTimeMilliseconds(now));
            store.Db.Execute("UPDATE channels SET enabled=1");
            store.Db.Execute("UPDATE guide_airings SET category='movie'");
            var airing = store.Db.Scalar<string>("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.guide_key='g'")!;
            var other = store.Db.Scalar<string>("SELECT a.id FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id WHERE g.guide_key='h'")!;
            Job(store, "a", "f", now + H, now + 3 * H, programme: store.Db.Transaction(() => GuideCatalog.Materialize(store.Db, "f", airing)));
            Require(BookingLimits.Booked(store.Db, other), "the same film at the same time could be recorded twice");
        })));
        yield return ("limits-mcp-clients-get-reasons-they-know", () =>
        {
            // What tools/dvr-mcp accepts. It turns anything else into "response-invalid".
            foreach (var code in new[] { BookingLimits.AlreadyBooked, BookingLimits.TooManyCourt, BookingLimits.TooMany })
                Require(LocalMcpRecordingEndpoints.Known(code) == "one-ingest-conflict", code + " is not something the client knows");
            var refused = LocalMcpRecordingEndpoints.KnownPayload("""{"type":"about:blank","code":"airing-already-booked","title":"airing-already-booked","status":409,"clientIntentKey":"k","state":"refused"}""");
            Require(refused == """{"type":"about:blank","code":"one-ingest-conflict","title":"one-ingest-conflict","status":409,"clientIntentKey":"k","state":"refused"}""", refused);
            const string booked = """{"clientIntentKey":"k","state":"committed"}""";
            Require(LocalMcpRecordingEndpoints.KnownPayload(booked) == booked, "a booking was changed");
        });
        yield return ("limits-followed-show-books-beside-another-recording", () => WithLimit(4, () => WithStore((store, now) =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(now);
            SeedSource(store, "s", "Provider", [("f", "g", "One")], [("g", "Evening Show", 60, 30, null)], at);
            var identity = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=107374182400,root_volume=?,root_file_id=? WHERE id=1", identity.Volume, identity.FileId);
            store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','fixture','unused',1,?)", now);
            store.Db.Execute("UPDATE channels SET enabled=1");
            Job(store, "other", "elsewhere", now + H, now + 2 * H);
            var readiness = new RecordingReadinessService(store, new FindService(store), new ReadOnlyStorageObservation(store));
            var watch = new SeriesWatch(store, readiness, new RecordingIntentService(store, readiness, new ReadOnlyStorageObservation(store), new SchedulingService(store)));
            var rule = watch.Follow("u", new FollowSeries(store.Db.Scalar<string>("SELECT id FROM guide_airings")!, "f"));
            watch.Edit("u", rule.Id, new EditSubscription("auto", rule.Version, 0, 0));
            watch.CheckAsync("u", rule.Id, default).GetAwaiter().GetResult();
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE title='Evening Show' AND state='scheduled'") == 1, "the followed show wasn't booked beside another recording");
        })));
    }
}
