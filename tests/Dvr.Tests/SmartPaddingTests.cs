using Dvr.Host;
using static R43Fixture;

internal static class SmartPaddingTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("padding-needs-two-recordings", () =>
            Require(SmartPadding.Learned([1200]) == 0, "one sample used"));
        yield return ("padding-never-late-adds-nothing", () =>
            Require(SmartPadding.Learned([0, 0, 0]) == 0, "zero overruns padded"));
        yield return ("padding-ignores-single-freak-overrun", () =>
        {
            // One 50-minute overtime game, the rest ran ~10 minutes late: pad for ~10 (+1 min margin), not 50.
            Require(SmartPadding.Learned([3000, 600, 540, 0]) == 660, "learned " + SmartPadding.Learned([3000, 600, 540, 0]));
        });
        yield return ("padding-is-capped-at-an-hour", () =>
            Require(SmartPadding.Learned([7200, 7200]) == SmartPadding.MaximumSeconds, "cap"));
        yield return ("padding-learns-from-guide-moving-end-later", () => WithStore((store, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            SeedSource(store, "s", "P", [("f", "tsn.ca", "TSN")], [("tsn.ca", "Hockey Night", -30, 150, null)], now);
            var programme = store.Db.Query("SELECT p.id,p.start_ms,p.end_ms FROM programmes p JOIN guide_airings a ON a.id=p.airing_id LIMIT 1").SingleOrDefault();
            if (programme is null)
            {
                var airing = store.Db.Query("SELECT id FROM guide_airings LIMIT 1").Single();
                GuideCatalog.Materialize(store.Db, "f", (string)airing["id"]!);
                programme = store.Db.Query("SELECT id,start_ms,end_ms FROM programmes LIMIT 1").Single();
            }
            var start = (long)programme["start_ms"]!; var end = (long)programme["end_ms"]!;
            Job(store, "game", "f", start, end + 120_000, state: "recording", programme: (string)programme["id"]!, title: "Hockey Night");
            SmartPadding.Observe(store, now.ToUnixTimeMilliseconds());
            // Guide refresh: the game now runs 25 minutes long.
            store.Db.Execute("UPDATE guide_airings SET end_ms=end_ms+1500000");
            SmartPadding.Observe(store, now.ToUnixTimeMilliseconds());
            store.Db.Execute("UPDATE jobs SET state='complete' WHERE id='game'");
            SmartPadding.Observe(store, now.ToUnixTimeMilliseconds());
            Require(store.Db.Scalar<long>("SELECT overrun_seconds FROM padding_samples WHERE job_id='game'") == 1500, "overrun not 25 min");
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM padding_watch") == 0, "watch not cleared");
            Require(SmartPadding.Suggest(store, "Hockey Night").Seconds == 0, "suggested after one sample");
            store.Db.Execute("INSERT INTO padding_samples(job_id,title_fold,overrun_seconds,observed_ms) VALUES('g2','hockey night',1200,?)", now.ToUnixTimeMilliseconds());
            Require(SmartPadding.Suggest(store, "HOCKEY NIGHT").Seconds == 1260, "suggest " + SmartPadding.Suggest(store, "Hockey Night").Seconds);
        }));
        yield return ("padding-never-stops-a-followed-show-being-booked", () => WithStore((store, now) =>
        {
            // Two followed shows back to back, then a manual booking 5 minutes after the second.
            SeedSource(store, "s", "P", [("f", "tsn.ca", "TSN")], [("tsn.ca", "Hockey Night", 60, 60, "dd_progid:EP1.1"), ("tsn.ca", "Late Show", 120, 60, "dd_progid:EP2.1")], DateTimeOffset.UtcNow);
            var root = OwnedFileDeletion.ReadDirectory(store.MediaRoot);
            store.Db.Execute("UPDATE channels SET enabled=1");
            store.Db.Execute("UPDATE settings SET storage_approved=1,reserve_bytes=0,quota_bytes=1048576,root_volume=?,root_file_id=? WHERE id=1", root.Volume, root.FileId);
            store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','u','x',1,0)");
            var guide = store.Db.Scalar<string>("SELECT id FROM source_guides")!;
            foreach (var title in new[] { "Hockey Night", "Late Show" })
            {
                store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version) VALUES(?,'u',1,?,'f',?,?,'auto',1)",
                    title, guide, title, FindFold.Normalize(title));
                foreach (var n in new[] { 1, 2 })
                    store.Db.Execute("INSERT INTO padding_samples(job_id,title_fold,overrun_seconds,observed_ms) VALUES(?,?,1200,?)", title + n, FindFold.Normalize(title), now);
            }
            var late = store.Db.Query("SELECT id,end_ms FROM guide_airings WHERE title='Late Show'").Single();
            Job(store, "manual", "other", (long)late["end_ms"]! + 300_000, (long)late["end_ms"]! + 3_900_000);
            var storage = new ReadOnlyStorageObservation(store);
            var readiness = new RecordingReadinessService(store, new FindService(store), storage);
            var watch = new SeriesWatch(store, readiness, new RecordingIntentService(store, readiness, storage, new SchedulingService(store)));
            foreach (var title in new[] { "Hockey Night", "Late Show" }) watch.CheckAsync("u", title, default).GetAwaiter().GetResult();
            long Extra(string title) => store.Db.Scalar<long>("SELECT COALESCE(MAX(j.end_ms-a.end_ms),-1) FROM jobs j JOIN programmes p ON p.id=j.programme_id JOIN guide_airings a ON a.id=p.airing_id WHERE a.title=?", title);
            Require(Extra("Hockey Night") == 0, "first show: extra " + Extra("Hockey Night"));
            Require(Extra("Late Show") == 300_000, "second show doesn't use the room there is: " + Extra("Late Show"));
            // With nothing in the way the learned time is used in full.
            Require(SeriesWatch.PostPadding(store, (string)late["id"]!, (long)late["end_ms"]!, 60, 1260) == 1260, "free slot lost its extra time");
        }));
        yield return ("padding-cancelled-recordings-teach-nothing", () => WithStore((store, now) =>
        {
            store.Db.Execute("INSERT INTO padding_watch(job_id,title_fold,first_end_ms,latest_end_ms,updated_ms) VALUES('x','t',0,600000,0)");
            Job(store, "x", "c", now - 100, now + 100, state: "cancelled");
            SmartPadding.Observe(store, now);
            Require(store.Db.Scalar<long>("SELECT COUNT(*) FROM padding_samples") == 0, "cancelled job sampled");
        }));
    }
}
