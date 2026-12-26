using Dvr.Host;
using static R43Fixture;

internal static class PictureWatchTests
{
    private static string? After(params FeedPicture?[] seen)
    {
        var watch = new PictureWatch();
        foreach (var picture in seen) watch.Observe(picture);
        return watch.Trouble;
    }

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        FeedPicture good = new(1920, 1080, "h264", true, true), still = good with { Moving = false }, quiet = good with { Sound = false }, unsure = good with { Moving = null };
        yield return ("picture-watch-needs-the-same-trouble-several-times", () =>
        {
            Require(After(still) is null, "one still look was enough");
            Require(After(still, still) == PictureWatch.Frozen, "a frozen picture was missed");
            Require(After(still, good, still) is null, "a picture that moved again still counted");
            Require(After(quiet, quiet) is null && After(quiet, quiet, quiet) == PictureWatch.Silent, "silence");
            Require(After(quiet, quiet, good, quiet) is null, "sound came back");
        });
        yield return ("picture-watch-unmeasured-proves-nothing", () =>
        {
            Require(After(still, null, still) == PictureWatch.Frozen && After(null, null, null) is null, "a failed look changed the count");
            Require(After(still, unsure, still) == PictureWatch.Frozen && After(unsure, unsure) is null, "an unclear look counted");
        });
        yield return ("picture-watch-goes-on-after-a-look-that-fails-or-hangs", () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "dvr-look-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
            try
            {
                var looks = 0; var watch = new PictureWatch(); using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                void Piece(int n) => File.WriteAllBytes(Path.Combine(folder, $"segment-{n:D6}.ts"), new byte[188]);
                for (var i = 0; i < 3; i++) Piece(i);
                var following = watch.Follow(folder, (_, _) =>
                {
                    var look = ++looks; for (var i = 0; i < 3; i++) Piece(look * 3 + i);
                    return look switch { 1 => throw new InvalidOperationException("worker-start-failed"), 2 => new TaskCompletionSource<FeedPicture?>().Task, 3 => Task.FromCanceled<FeedPicture?>(new(true)), _ => Task.FromResult<FeedPicture?>(still) };
                }, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(200), stop.Token);
                while (watch.Trouble is null && !following.IsCompleted && !stop.IsCancellationRequested) Thread.Sleep(20);
                Require(watch.Trouble == PictureWatch.Frozen, $"stopped watching after look {looks}: {following.Status}");
                stop.Cancel(); try { following.Wait(); } catch (AggregateException) { }
                Require(following.IsCanceled, "went on after the recording ended");
            }
            finally { Directory.Delete(folder, true); }
        });
        yield return ("picture-watch-frozen-and-silent-feeds-are-left-at-once-and-remembered", () => WithStore((store, now) =>
        {
            foreach (var code in new[] { PictureWatch.Frozen, PictureWatch.Silent })
            {
                Require(RecorderService.CanSwitchFeed(code, true, null, 0, null), code + " can't switch");
                FeedCaptureHistory.Observe(store, "c", code, 0, code, null, null);
                Require(store.Db.Scalar<string>("SELECT source_error FROM feed_capture_samples WHERE recording_id=?", code) == code, code + " not remembered");
            }
        }));
        yield return ("picture-watch-knows-how-long-the-picture-stood-still", () =>
        {
            DateTimeOffset At(int seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds);
            var watch = new PictureWatch();
            watch.Observe(good, At(0), At(20)); watch.Observe(still, At(20), At(40));
            Require(watch.Spells(At(45)).Count == 0, "one still look is no trouble");
            watch.Observe(still, At(40), At(60)); watch.Observe(still, At(60), At(80));
            Require(watch.Spells(At(85)).SequenceEqual([new(PictureWatch.Frozen, At(20), At(85))]), "still going: " + string.Join(",", watch.Spells(At(85))));
            watch.Observe(good, At(80), At(100)); watch.Observe(good, At(100), At(120));
            Require(watch.Spells(At(125)).SequenceEqual([new(PictureWatch.Frozen, At(20), At(80))]), "moved again: " + string.Join(",", watch.Spells(At(125))));
        });
        yield return ("recording-check-flags-a-long-still-picture-and-books-it-again", () => WithStore((store, now) =>
        {
            void Seed(string id, string cause, int seconds)
            {
                store.Db.Execute("INSERT INTO programmes(id,channel_id,title,start_ms,end_ms,identity,category) VALUES(?,?,?,?,?,'none','tv')", "p-" + id, "c", "Show " + id, now - 7_200_000, now - 3_600_000);
                Job(store, id, "c", now - 7_200_000, now - 3_600_000, "partial");
                store.Db.Execute("UPDATE jobs SET created_ms=? WHERE id=?", now - 8_000_000, id);
                store.Db.Execute("UPDATE recordings SET has_media=1,finished_ms=? WHERE id=?", now - 3_600_000, "r-" + id);
                store.Db.Execute("INSERT INTO recording_segments(id,recording_id,epoch,ordinal,relative_path,duration_seconds,sealed_ms,byte_length) VALUES(?,?,0,0,'x',3600,0,1)", "s-" + id, "r-" + id);
                store.Db.Execute("INSERT INTO gaps(id,recording_id,start_ms,end_ms,precision,cause) VALUES(?,?,?,?,'estimated',?)", "g-" + id, "r-" + id, now - 7_000_000, now - 7_000_000 + seconds * 1000L, cause);
            }
            Seed("long", PictureWatch.Frozen, 1200); Seed("short", PictureWatch.Frozen, 45); Seed("quiet", PictureWatch.Silent, 600); Seed("dropped", "source-closed", 600);
            ShowCheck.Run(store, now, default);
            string? Code(string id) => store.Db.Scalar<string>("SELECT code FROM recording_checks WHERE recording_id=?", "r-" + id);
            Require(Code("long") == ShowCheck.Still && Code("quiet") == ShowCheck.Quiet && Code("short") is null && Code("dropped") is null, $"flags: {Code("long")},{Code("quiet")},{Code("short")},{Code("dropped")}");
            var shown = System.Text.Json.JsonSerializer.Serialize(ShowCheck.Report(store));
            Require(shown.Contains("The picture stood still for about 20 minutes.") && shown.Contains("There was no sound for about 10 minutes."), shown);
            Require(Redo.Wanting(store, now).Order().SequenceEqual(["r-long", "r-quiet"]), "booked again: " + string.Join(",", Redo.Wanting(store, now)));
        }));
        yield return ("playlist-long-lists-are-read-in-full-or-refused", () =>
        {
            static string List(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"#EXTINF:-1,Channel {i}\nhttps://synthetic.invalid/{i}.ts\n"));
            Require(CatalogImporter.Entries(List(60_000)).Length == 60_000, "a long playlist was cut short");
            var refused = false;
            try { CatalogImporter.Entries(List(CatalogImporter.MostEntries + 1)); } catch (InvalidOperationException ex) { refused = ex.Message == "playlist-entry-limit"; }
            Require(refused, "an oversized playlist was accepted");
        });
    }
}
