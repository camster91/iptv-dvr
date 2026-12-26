using Dvr.Host;
using static R43Fixture;

internal static class CommercialLearningTests
{
    private const int Rate = AudioFingerprint.SampleRate;

    // Repeatable made-up audio: a new random chord every 120 ms. Same seed, same sound.
    private static short[] Sound(int seed, double seconds, double volume = 1)
    {
        var random = new Random(seed);
        var samples = new short[(int)(seconds * Rate)];
        for (var at = 0; at < samples.Length; at += Rate * 12 / 100)
        {
            var tones = Enumerable.Range(0, 5).Select(_ => (Step: 2 * Math.PI * (300 + random.NextDouble() * 2600) / Rate, Level: 800 + random.NextDouble() * 2500)).ToArray();
            for (var i = at; i < Math.Min(samples.Length, at + Rate * 12 / 100); i++)
                samples[i] = (short)(volume * tones.Sum(tone => tone.Level * Math.Sin(tone.Step * i)));
        }
        return samples;
    }

    private static uint[] Print(params short[][] parts) => AudioFingerprint.Compute(parts.SelectMany(part => part).ToArray());
    private static bool Near(double a, double b, double by = 1.2) => Math.Abs(a - b) <= by;
    private static string Show(IEnumerable<(double Start, double End)> ranges) => string.Join(" ", ranges.Select(r => $"{r.Start:0.0}-{r.End:0.0}"));

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("commercial-sound-match-finds-same-advert-only", () =>
        {
            var other = Print(Sound(1, 13.01), Sound(99, 15, 0.6), Sound(2, 10));
            var mine = Print(Sound(3, 20), Sound(99, 15), Sound(4, 10));
            var matches = AudioFingerprint.FindMatches(mine, other, AudioFingerprint.Index(other), 75);
            Require(matches.Count == 1, $"expected one match, got {matches.Count}");
            Require(Near(matches[0].Start / 25.0, 20) && Near(matches[0].End / 25.0, 35), $"match at {matches[0].Start / 25.0}-{matches[0].End / 25.0}");
            Require(AudioFingerprint.Compute(new short[Rate * 5]).All(x => x == 0), "silence must not be matchable");
        });

        yield return ("commercial-advert-needs-three-recordings", () =>
        {
            // The advert (99) was missed here at 20-35 s. Both others cut it.
            var mine = Print(Sound(3, 20), Sound(99, 15), Sound(4, 25));
            CommercialLearning.Known Other(int seed) => new(Print(Sound(seed, 10), Sound(99, 15), Sound(seed + 1, 10)), [(0, 10), (25, 35)]);
            List<(double Start, double End)> keep = [(0, 60)];
            var one = CommercialLearning.Improve(keep, 60, 36, CommercialLearning.Count(mine, keep, [Other(10)]), null);
            Require(one.Count == 1, "one other recording was enough");
            var two = CommercialLearning.Improve(keep, 60, 36, CommercialLearning.Count(mine, keep, [Other(10), Other(20)]), null);
            Require(two.Count == 2 && Near(two[0].End, 20) && Near(two[1].Start, 35), "advert not removed: " + Show(two));
            var floor = CommercialLearning.Improve(keep, 60, 50, CommercialLearning.Count(mine, keep, [Other(10), Other(20)]), null);
            Require(floor.SequenceEqual(keep), "went below the floor: " + Show(floor));
        });

        yield return ("commercial-show-intro-is-not-an-advert", () =>
        {
            // The intro (77) repeats everywhere. Two sloppy cuts removed it, two kept it.
            var mine = Print(Sound(3, 20), Sound(77, 15), Sound(4, 25));
            CommercialLearning.Known Other(int seed, bool cut) => new(Print(Sound(seed, 10), Sound(77, 15), Sound(seed + 1, 10)), cut ? [(0, 10), (25, 35)] : [(0, 35)]);
            List<(double Start, double End)> keep = [(0, 60)];
            var result = CommercialLearning.Improve(keep, 60, 36, CommercialLearning.Count(mine, keep, [Other(10, true), Other(20, true), Other(30, false), Other(40, false)]), null);
            Require(result.SequenceEqual(keep), "intro removed: " + Show(result));
        });

        yield return ("commercial-trimmed-ends-are-not-breaks", () =>
        {
            // The show's titles (77) were trimmed off the start of one recording and the end of another.
            var mine = Print(Sound(3, 20), Sound(77, 15), Sound(4, 25));
            CommercialLearning.Known start = new(Print(Sound(77, 15), Sound(10, 20)), [(15, 35)]), end = new(Print(Sound(11, 20), Sound(77, 15)), [(0, 20)]);
            List<(double Start, double End)> keep = [(0, 60)];
            var votes = CommercialLearning.Count(mine, keep, [start, end]);
            Require(votes.Cut.All(x => x == 0), "trimmed ends counted as breaks");
            Require(CommercialLearning.Improve(keep, 60, 36, votes, null).SequenceEqual(keep), "titles removed");
        });

        yield return ("commercial-adverts-stay-known-when-their-recordings-are-gone", () => WithStore((store, now) =>
        {
            CommercialLearning.Known Other(int seed) => new(Print(Sound(seed, 10), Sound(99, 15), Sound(seed + 1, 10)), [(0, 10), (25, 35)]);
            CommercialLearning.Known[] both = [Other(10), Other(20)];
            void Learn(uint[] sound, List<(double Start, double End)> keep, CommercialLearning.Known[] others, long at) =>
                KnownAdverts.Learn(store, sound, keep, CommercialLearning.Count(sound, keep, others), KnownAdverts.Find(store, sound), at);
            long Known() => store.Db.Scalar<long>("SELECT COUNT(*) FROM commercial_adverts");
            var third = Print(Sound(3, 20), Sound(99, 15), Sound(4, 25));
            Learn(third, [(0, 20), (35, 60)], [both[0]], now);
            Require(Known() == 0, "an advert seen in two recordings is already known");
            Learn(third, [(0, 20), (35, 60)], both, now);
            Learn(third, [(0, 20), (35, 60)], both, now + 1);
            Require(Known() == 1 && store.Db.Scalar<long>("SELECT seen FROM commercial_adverts") == 2, $"{Known()} adverts are remembered instead of one");
            // Years later: no recording of back then is left, and the ad detector missed it.
            var later = Print(Sound(30, 40), Sound(99, 15), Sound(31, 25)); List<(double Start, double End)> keep = [(0, 80)];
            var found = KnownAdverts.Find(store, later);
            var cut = CommercialLearning.Improve(keep, 80, 48, CommercialLearning.Count(later, keep, [], found), null);
            Require(cut.Count == 2 && Near(cut[0].End, 40) && Near(cut[1].Start, 55), "the known advert stayed in: " + Show(cut));
            // Shows keep it after all, so it is their own tune and not an advert.
            CommercialLearning.Known Tune(int seed) => new(Print(Sound(seed, 10), Sound(99, 15), Sound(seed + 1, 10)), [(0, 35)]);
            Learn(later, keep, [Tune(40), Tune(50)], now + 2);
            Require(Known() == 0, "a show's own tune is still called an advert");
        }));

        yield return ("commercial-usual-length-and-suspects", () =>
        {
            (double, double, double)[] earlier = [(1800, 1260, 1080), (1810, 1270, 1080), (1805, 1500, 1080), (1800, 1000, 1080), (3600, 2500, 2160)];
            Require(CommercialLearning.Expected(earlier, 1800) is { } usual && Near(usual, 1265, 0.1), "usual length: " + CommercialLearning.Expected(earlier, 1800));
            Require(CommercialLearning.Expected(earlier[..2], 1800) is null, "two recordings are not enough");
            Require(CommercialLearning.KeepsTooMuch([(0, 1500)], 1265) && !CommercialLearning.KeepsTooMuch([(0, 1300)], 1265), "suspect test wrong");
        });

        yield return ("commercial-recheck-needs-evidence", () =>
        {
            const int seconds = 1800;
            int[] cut = new int[seconds * 25], kept = new int[seconds * 25];
            // One other recording cut this sound at 600-660 s, and also at 30-90 s (the opening) here.
            Array.Fill(cut, 1, 600 * 25, 60 * 25); Array.Fill(cut, 1, 30 * 25, 60 * 25);
            List<(double Start, double End)> keep = [(0, 900), (1000, 1100), (1200, 1800)];
            var votes = new CommercialLearning.Votes(cut, kept);
            var normal = CommercialLearning.Improve(keep, seconds, 1080, votes, null);
            Require(normal.SequenceEqual(keep), "re-checked without a usual length");
            var suspect = CommercialLearning.Improve(keep, seconds, 1080, votes, 1300);
            Require(suspect.Count == 4 && suspect[0] == (0, 600) && suspect[1] == (660, 900), "suspect part not removed: " + Show(suspect));
            // The piece at 1000-1100 has no logo while the show does: an advert, once the logo is trusted.
            var share = Enumerable.Range(0, seconds).Select(t => t is >= 900 and < 1200 or >= 600 and < 660 ? 0.0 : 1.0).ToArray();
            var logo = CommercialLearning.Improve(keep, seconds, 1080, votes, 1300, new LogoTrack(share));
            Require(logo.Count == 3 && !logo.Contains((1000, 1100)), "logo evidence ignored: " + Show(logo));
            var blind = CommercialLearning.Improve(keep, seconds, 1080, votes, 1300, new LogoTrack(new double[seconds]));
            Require(blind.Contains((1000, 1100)), "a useless logo was trusted");
            // Much too long, but no evidence at all: nothing is cut.
            var unsure = CommercialLearning.Improve([(0, 1800)], seconds, 1080, new(new int[seconds * 25], new int[seconds * 25]), 1300);
            Require(unsure.Count == 1, "cut without evidence");
        });

        yield return ("commercial-learns-from-existing-cut-copy", () =>
        {
            var source = Print(Sound(1, 30), Sound(2, 20), Sound(3, 40), Sound(4, 15), Sound(5, 25));
            var copy = Print(Sound(1, 30), Sound(3, 40), Sound(5, 25));
            var keep = CommercialLearning.RecoverKeep(copy, source);
            Require(keep.Count == 3 && Near(keep[0].End, 30) && Near(keep[1].Start, 50) && Near(keep[1].End, 90) && Near(keep[2].Start, 105), Show(keep));
        });

        yield return ("commercial-each-show-gets-its-own-setting", () => WithStore((store, now) =>
        {
            var at = now;
            void Came(string show, string result, double kept, AdSetting setting = AdSetting.Normal) => CommercialTuning.Save(store, "r" + ++at, show, result, kept, setting, at);
            AdSetting Set(string show) => CommercialTuning.For(store, "next", show);
            Require(Set("Judge Fixture") == AdSetting.Normal, "a new show isn't normal");
            foreach (var kept in new[] { 0.86, 0.7, 0.88 }) Came("Judge Fixture", CommercialTuning.Cut, kept);
            Require(Set("JUDGE FIXTURE") == AdSetting.Thorough, "a show that keeps its adverts isn't looked at harder");
            for (var i = 0; i < 4; i++) Came("Judge Fixture", CommercialTuning.Cut, 0.69, AdSetting.Thorough);
            Require(Set("Judge Fixture") == AdSetting.Thorough, "what worked was dropped");
            for (var i = 0; i < 6; i++) Came("Hockey", CommercialTuning.Cut, 0.68);
            Require(Set("Hockey") == AdSetting.Normal, "a good show was changed");
            for (var i = 0; i < 6; i++) Came("Film without ads", CommercialTuning.NoBreaks, 1);
            Require(Set("Film without ads") == AdSetting.Normal, "looks for adverts that aren't there");
            Came("Court Fixture", CommercialTuning.TooShort, 0); Came("Court Fixture", CommercialTuning.Cut, 0.7, AdSetting.Gentle);
            Require(Set("Court Fixture") == AdSetting.Gentle, "a show that was cut into isn't treated carefully");
            for (var i = 0; i < 6; i++) Came("Court Fixture", CommercialTuning.Cut, 0.95, AdSetting.Gentle);
            Require(Set("Court Fixture") != AdSetting.Gentle, "stays careful although the adverts stay in");
            Require(CommercialTuning.Shows(store).Single(x => x.Title == "Hockey") is { Recordings: 6, Setting: AdSetting.Normal, Kept: > 0.67 and < 0.69 }, "the list is wrong");
            string[] ini = ["detect_method=43 ;x", "global_threshold=1.10 ;usual"];
            Require(CommercialTuning.Threshold(ini, AdSetting.Thorough) == "global_threshold=1" && CommercialTuning.Threshold([], AdSetting.Gentle) == "global_threshold=1.3", "wrong number for Comskip");
        }));

        yield return ("commercial-odd-amount-of-ads-is-not-trusted", () =>
        {
            const double hour = 1800;
            string? Doubt(double kept, double? show = null, double? channel = null, double duration = hour) => CommercialLearning.Doubt([(0, kept)], duration, duration * 0.6, show, channel);
            Require(Doubt(1270) is null && Doubt(1400) is null, "an ordinary half hour is doubted");
            Require(Doubt(1000) == CommercialLearning.TooMuch, "a cut below the floor is trusted");
            Require(Doubt(1650) == CommercialLearning.TooLittle, "two and a half minutes of ads in half an hour is trusted");
            Require(Doubt(1650, channel: 0.1) is null, "a channel with few ads is doubted for ever");
            Require(Doubt(1650, show: 1640) is null, "a show with few ads is doubted for ever");
            Require(Doubt(1540, show: 1250) == CommercialLearning.TooLittle, "half of this show's ads are missing, and that is trusted");
            Require(Doubt(1100, show: 1400) == CommercialLearning.TooMuch, "five minutes of the show are gone, and that is trusted");
            Require(Doubt(1150, channel: 0.1) == CommercialLearning.TooMuch, "a channel with few ads suddenly has eleven minutes, and that is trusted");
            Require(Doubt(580, duration: 600) is null, "a short clip is doubted");
        });

        yield return ("commercial-new-show-starts-with-what-its-channel-taught", () => WithStore((store, now) =>
        {
            var at = now;
            void Came(string show, string channel, double kept, string result = CommercialTuning.Cut) => CommercialTuning.Save(store, "r" + ++at, show, result, kept, AdSetting.Normal, at, channel);
            AdSetting Set(string show, string? channel) => CommercialTuning.For(store, "next", show, channel);
            foreach (var show in new[] { "One", "Two", "Three" }) Came(show, "loud", 0.85);
            foreach (var show in new[] { "Four", "Five", "Six" }) Came(show, "good", 0.7);
            Require(Set("New", "loud") == AdSetting.Thorough && Set("New", "good") == AdSetting.Normal && Set("New", null) == AdSetting.Normal, "the channel taught a new show nothing");
            foreach (var kept in new[] { 0.7, 0.69, 0.71 }) Came("Known", "loud", kept);
            Require(Set("Known", "loud") == AdSetting.Normal, "the channel overrules what the show itself taught");
            Require(CommercialTuning.UsualAds(store, "next", "good") is { } usual && Near(usual, 0.3, 0.001), "the channel's usual ads are wrong");
            Require(CommercialTuning.UsualAds(store, "next", "unknown") is null, "an unknown channel has usual ads");
            // Results from before channels were written down get theirs from the recording.
            Job(store, "old", "c-old", now, now + 1, "complete");
            store.Db.Execute("INSERT INTO commercial_outcomes(recording_id,title,title_fold,result,kept,setting,at_ms) VALUES('r-old','Old','old','cut',0.7,'Normal',1)");
            CommercialTuning.Migrate(store);
            Require(store.Db.Scalar<string>("SELECT channel FROM commercial_outcomes WHERE recording_id='r-old'") == "c-old", "earlier results have no channel");
        }));

        yield return ("commercial-cuts-from-before-dont-hold-a-better-one-back", () => WithStore((store, now) =>
        {
            // The old version left three minutes of adverts in, every time.
            void Cut(string id, double kept, int version)
            {
                CommercialHistory.Save(store, id, "Show", 1800, 1080, [(0, kept)], [1, 2], now);
                CommercialTuning.Save(store, id, "Show", CommercialTuning.Cut, kept / 1800, AdSetting.Normal, now, "ch");
                store.Db.Execute("INSERT INTO commercial_exports(recording_id,state,attempt_version) VALUES(?,'published',?)", id, version);
            }
            string? Doubt(double kept) => CommercialTuning.Doubt(store, "next", "Show", "ch", 1800, 1080)([(0, kept)]);
            for (var i = 0; i < 3; i++) Cut("old" + i, 1500, 6);
            Require(Doubt(1230) is null, "a cut that finds more than the old version did is doubted");
            Require(Doubt(1000) == CommercialLearning.TooMuch, "a cut below the floor is trusted");
            Require(Doubt(1700) == CommercialLearning.TooLittle, "what the old version found no longer counts at all");
            for (var i = 0; i < 3; i++) Cut("new" + i, 1500, 7);
            Require(Doubt(1230) == CommercialLearning.TooMuch, "what this version found doesn't count");
        }));

        yield return ("commercial-channel-keeps-the-way-that-finds-its-breaks", () => WithStore((store, now) =>
        {
            var start = CommercialWays.Order(store, "ch");
            Require(start[0] == "silence-and-scenes" && start[^1] == CommercialWays.Usual, "starts with " + start[0]);
            // Truth: breaks at 300-480 and 900-1080. Listening for silence takes 200 seconds of show here.
            List<(double Start, double End)> truth = [(0, 300), (480, 900), (1080, 1800)], greedy = [(0, 300), (480, 900), (1280, 1800)], adverts = [(300, 480), (900, 1080)];
            var found = new Dictionary<string, List<(double Start, double End)>> { ["silence-and-scenes"] = greedy, ["silence"] = greedy, [CommercialWays.Usual] = truth };
            CommercialWays.Learn(store, "ch", found, truth, adverts, 1800, now); CommercialWays.Learn(store, "ch", found, truth, adverts, 1800, now);
            Require(CommercialWays.Order(store, "ch")[0] == "silence-and-scenes", "two recordings changed a channel");
            CommercialWays.Learn(store, "ch", found, truth, [(300, 340)], 1800, now);
            Require(CommercialWays.Order(store, "ch")[0] == "silence-and-scenes", "a recording without known adverts counted");
            CommercialWays.Learn(store, "ch", found, truth, adverts, 1800, now);
            Require(CommercialWays.Order(store, "ch")[0] == CommercialWays.Usual, "the way that takes the show is still used");
            Require(CommercialWays.Order(store, "other")[0] == "silence-and-scenes", "another channel changed as well");
            // Leaving known adverts in counts too.
            found = new() { ["silence-and-scenes"] = [(0, 1800)], ["silence"] = truth, [CommercialWays.Usual] = [(0, 1800)] };
            for (var i = 0; i < 3; i++) CommercialWays.Learn(store, "third", found, truth, adverts, 1800, now);
            Require(CommercialWays.Order(store, "third")[0] == "silence", "the way that finds the breaks isn't used");
        }));

        yield return ("commercial-looking-harder-leaves-the-ends-alone", () =>
        {
            var keep = CommercialWays.KeepEnds([(140, 480), (620, 1700)], [(94, 480), (560, 1790)]);
            Require(keep.SequenceEqual([(94, 480), (620, 1790)]), Show(keep));
            Require(CommercialWays.KeepEnds([], [(5, 10)]).SequenceEqual([(5, 10)]), "a way that failed took everything");
            var ini = CommercialWays.Settings(["detect_method=43 ;signs", "output_framearray=1", "max_volume=500"], CommercialWays.Extra[0]).ToArray();
            Require(ini.SequenceEqual(["max_volume=500", "detect_method=111", "output_framearray=0"]), string.Join(",", ini));
        });

        yield return ("commercial-history-and-logos-are-remembered", () => WithStore((store, now) =>
        {
            uint[] sound = [1, 0, uint.MaxValue, 42];
            CommercialHistory.Save(store, "a", "Judge Fixture", 1800, 1080, [(0, 100.5), (200, 1400)], sound, now);
            CommercialHistory.Save(store, "b", "JUDGE FIXTURE", 1800, 1080, [(0, 1300)], sound, now);
            CommercialHistory.Save(store, "c", "Judge Fixture", 1800, 1080, [(0, 1310)], sound, now);
            var known = CommercialHistory.Others(store, "b").ToArray();
            Require(known.Length == 2 && known.All(k => k.Frames.SequenceEqual(sound)), "sound pattern did not survive");
            Require(known.Any(k => k.Keep.SequenceEqual([(0, 100.5), (200, 1400)])), "cut list did not survive");
            Require(CommercialHistory.Expected(store, "x", "judge fixture", 1800) is { } usual && Near(usual, 1300, 1), "usual length not learned");
            Require(CommercialHistory.Expected(store, "a", "judge fixture", 1800) is null, "a recording taught itself");

            Require(ChannelLogos.Take(store, "ch|1x1") is null, "logo from nowhere");
            ChannelLogos.Learn(store, "ch|1x1", "poor", 0.3, false, now);
            Require(ChannelLogos.Take(store, "ch|1x1") is null, "unreliable logo saved");
            ChannelLogos.Learn(store, "ch|1x1", "good", 0.7, false, now);
            ChannelLogos.Learn(store, "ch|1x1", "worse", 0.6, false, now);
            Require(ChannelLogos.Take(store, "ch|1x1") == "good", "best logo not kept");
            ChannelLogos.Learn(store, "ch|1x1", "better", 0.9, false, now);
            Require(ChannelLogos.Take(store, "ch|1x1") == "better", "better logo not used");
            var uses = Enumerable.Range(0, 5).Select(_ => ChannelLogos.Take(store, "ch|1x1")).ToArray();
            Require(uses.Count(x => x is null) == 1, "logo is never refreshed");
            ChannelLogos.Learn(store, "ch|1x1", null, 0.05, true, now);
            Require(ChannelLogos.Take(store, "ch|1x1") is null, "changed logo not forgotten");
        }));
    }
}
