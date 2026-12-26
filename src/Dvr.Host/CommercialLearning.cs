namespace Dvr.Host;

// What earlier recordings teach the commercial cutter. Pure decisions, no files or processes:
// - sound that sat in the cut breaks of other recordings is an advert here too;
// - how long a show normally is once its breaks are out.
internal static class CommercialLearning
{
    // An advert must be in this recording and in the cut breaks of two others: three recordings in all.
    internal const int OtherRecordingsNeeded = 2;
    internal const double MinimumKeptFraction = 0.60;
    private const int FramesPerSecond = AudioFingerprint.FramesPerSecond;
    private const int MinimumMatchFrames = 3 * FramesPerSecond;
    private const double MinimumAdSeconds = 4;
    // Two recordings sharing this much kept sound are the same episode, so a repeat proves nothing.
    private const int SameEpisodeFrames = 240 * FramesPerSecond;
    // The re-check stays away from the ends of the file, where show openings of this and the next programme sit.
    private const double OpeningSeconds = 180, ClosingSeconds = 240;

    internal sealed record Known(uint[] Frames, IReadOnlyList<(double Start, double End)> Keep);

    // For every 40 ms of the current recording: how many others had this sound inside a cut break,
    // and how many kept it. Show intros and bumpers repeat as well, but they are kept.
    // A break lies between two kept parts. What was trimmed off the start or end of a file is often the programme
    // before or after, or this show's own titles, so it proves nothing.
    internal sealed record Votes(int[] Cut, int[] Kept);

    internal static Votes Count(uint[] current, IReadOnlyList<(double Start, double End)> keep, IEnumerable<Known> others,
        IEnumerable<KnownAdverts.Heard>? adverts = null)
    {
        var votes = new Votes(new int[current.Length], new int[current.Length]);
        var mine = Mark(keep, current.Length);
        var index = AudioFingerprint.Index(current);
        Parallel.ForEach(others, new ParallelOptions { MaxDegreeOfParallelism = 2 }, other =>
        {
            if (other.Keep.Count == 0) return;
            var kept = Mark(other.Keep, other.Frames.Length);
            int first = (int)(other.Keep[0].Start * FramesPerSecond), last = (int)(other.Keep[^1].End * FramesPerSecond);
            var state = new byte[current.Length]; // 1 = in a cut break there, 2 = kept there
            foreach (var match in AudioFingerprint.FindMatches(other.Frames, current, index, MinimumMatchFrames))
                for (var i = match.Start; i < match.End; i++)
                    if (i >= first && i < last && state[i + match.Offset] != 1) state[i + match.Offset] = kept[i] ? (byte)2 : (byte)1;
            var shared = 0;
            for (var i = 0; i < state.Length; i++) if (state[i] == 2 && mine[i]) shared++;
            if (shared >= SameEpisodeFrames) return;
            lock (votes)
                for (var i = 0; i < state.Length; i++)
                    if (state[i] == 1) votes.Cut[i]++; else if (state[i] == 2) votes.Kept[i]++;
        });
        return adverts is null ? votes : WithAdverts(votes, adverts);
    }

    // A known advert was proven by three recordings, some of them long gone.
    internal static Votes WithAdverts(Votes votes, IEnumerable<KnownAdverts.Heard> adverts)
    {
        var cut = votes.Cut.ToArray();
        foreach (var advert in adverts)
            for (var i = advert.Start; i < Math.Min(advert.End, cut.Length); i++) cut[i] = Math.Max(cut[i], OtherRecordingsNeeded);
        return new(cut, votes.Kept);
    }

    internal static List<(double Start, double End)> RepeatedAds(Votes votes, int needed)
    {
        var ads = new List<(double Start, double End)>();
        for (var i = 0; i < votes.Cut.Length;)
        {
            if (!Is(i)) { i++; continue; }
            var end = i;
            while (end < votes.Cut.Length && Is(end)) end++;
            var run = (Start: (double)i / FramesPerSecond, End: (double)end / FramesPerSecond);
            // Tiny capture gaps split one advert into pieces.
            if (ads.Count > 0 && run.Start - ads[^1].End <= 3) ads[^1] = (ads[^1].Start, run.End);
            else ads.Add(run);
            i = end;
        }
        ads.RemoveAll(ad => ad.End - ad.Start < MinimumAdSeconds);
        return ads;
        // One earlier recording that missed this advert must not protect it forever.
        bool Is(int i) => votes.Cut[i] >= needed && votes.Kept[i] * 3 <= votes.Cut[i];
    }

    // Adds what was learned to a cut list. Never goes below the floor; when a step would, that step is dropped.
    internal static List<(double Start, double End)> Improve(IReadOnlyList<(double Start, double End)> keep, double duration,
        double floor, Votes votes, double? expected, LogoTrack? logo = null)
    {
        var result = Without(keep, RepeatedAds(votes, OtherRecordingsNeeded), votes);
        if (Length(result) < floor) result = keep.ToList();
        if (expected is not { } usual || !KeepsTooMuch(result, usual)) return result;
        // Much longer than this show usually is: accept one earlier recording as evidence, inside the programme only.
        var likely = RepeatedAds(votes, 1).Where(ad => ad.Start >= OpeningSeconds && ad.End <= duration - ClosingSeconds);
        var tighter = Without(result, likely.ToList(), votes);
        var lowest = Math.Max(floor, usual - Tolerance(usual));
        if (Length(tighter) >= lowest) result = tighter;
        // Still too long: short pieces between two breaks, where a reliable channel logo is missing. Shortest first,
        // and only until the length is normal again.
        if (logo is null || !logo.MarksShow(result)) return result;
        foreach (var piece in result.Skip(1).SkipLast(1).Where(piece => piece.End - piece.Start <= 150
            && logo.Share(piece.Start, piece.End) <= 0.1 && !KeptElsewhere(votes, piece.Start, piece.End, byAtLeast: 2))
            .OrderBy(piece => piece.End - piece.Start).ToList())
        {
            if (!KeepsTooMuch(result, usual) || Length(result) - (piece.End - piece.Start) < lowest) break;
            result.Remove(piece);
        }
        return result;
    }

    // A second detector pass may only take out parts no other recording kept.
    internal static List<(double Start, double End)> AcceptRefinement(IReadOnlyList<(double Start, double End)> keep,
        IReadOnlyList<(double Start, double End)> refined, double floor, Votes votes, double? expected)
    {
        var cuts = Remove(keep, refined).Where(cut => !KeptElsewhere(votes, cut.Start, cut.End)).ToList();
        var result = Remove(keep, cuts);
        return Length(result) >= Math.Max(floor, expected is { } usual ? usual - Tolerance(usual) : 0) ? result : keep.ToList();
    }

    internal static bool KeepsTooMuch(IEnumerable<(double Start, double End)> keep, double expected) =>
        Length(keep) > expected + Tolerance(expected);

    internal const string TooMuch = "too-much", TooLittle = "too-little";
    // About 28% of ordinary television is adverts.
    private const double OrdinaryAds = 0.28;

    // A cut that takes much more or much less than is usual here was probably got wrong, so nothing is cut then.
    // Usual is what this show has, otherwise its channel, otherwise television in general.
    internal static string? Doubt(IEnumerable<(double Start, double End)> keep, double duration, double floor, double? expected, double? channelAds)
    {
        var kept = Length(keep); var ads = duration - kept;
        if (kept < floor) return TooMuch;
        double? usual = expected is { } show ? Math.Max(0, duration - show) : channelAds * duration;
        if (usual is { } known && ads > known + Math.Max(180, duration * 0.12)) return TooMuch;
        return duration >= 900 && ads < (usual ?? OrdinaryAds * duration) / 2 ? TooLittle : null;
    }

    private static double Tolerance(double expected) => Math.Max(45, expected * 0.05);

    // Usual length of a show without its breaks, from earlier cuts of similar-length recordings.
    // Missed breaks only ever make a cut too long, so the shorter half is the better guide.
    internal static double? Expected(IReadOnlyList<(double Duration, double Kept, double Floor)> earlier, double duration)
    {
        var good = earlier.Where(x => Math.Abs(x.Duration - duration) <= duration * 0.08 && x.Kept >= x.Floor && x.Kept <= x.Duration * 0.85)
            .Select(x => x.Kept).Order().ToArray();
        if (good.Length < 3) return null;
        var half = good[..((good.Length + 1) / 2)];
        return (half[(half.Length - 1) / 2] + half[half.Length / 2]) / 2;
    }

    // Works out what an existing cut copy kept, by finding its sound in the original.
    internal static List<(double Start, double End)> RecoverKeep(uint[] cut, uint[] source)
    {
        var used = new List<AudioFingerprint.Match>();
        foreach (var match in AudioFingerprint.FindMatches(cut, source, AudioFingerprint.Index(source), MinimumMatchFrames)
            .OrderByDescending(match => match.End - match.Start))
            if (used.All(other => Math.Min(other.End, match.End) - Math.Max(other.Start, match.Start) < 60
                && other.Start < match.Start == other.Start + other.Offset < match.Start + match.Offset)) used.Add(match);
        var keep = new List<(double Start, double End)>();
        var offset = 0;
        foreach (var match in used.OrderBy(match => match.Start))
        {
            var range = (Start: (double)(match.Start + match.Offset) / FramesPerSecond, End: (double)(match.End + match.Offset) / FramesPerSecond);
            if (keep.Count > 0 && Math.Abs(match.Offset - offset) < 3 * FramesPerSecond) keep[^1] = (keep[^1].Start, Math.Max(keep[^1].End, range.End));
            else keep.Add((keep.Count > 0 ? Math.Max(keep[^1].End, range.Start) : range.Start, range.End));
            offset = match.Offset;
        }
        return keep;
    }

    internal static List<(double Start, double End)> Remove(IReadOnlyList<(double Start, double End)> keep,
        IEnumerable<(double Start, double End)> cuts)
    {
        var result = keep.ToList();
        foreach (var cut in cuts)
        {
            var next = new List<(double Start, double End)>();
            foreach (var range in result)
            {
                if (cut.End <= range.Start || cut.Start >= range.End) { next.Add(range); continue; }
                if (cut.Start - range.Start > 0.04) next.Add((range.Start, cut.Start));
                if (range.End - cut.End > 0.04) next.Add((cut.End, range.End));
            }
            result = next;
        }
        return result;
    }

    internal static double Length(IEnumerable<(double Start, double End)> ranges) => ranges.Sum(range => range.End - range.Start);

    // Adverts air back to back. A short piece left between a known advert and another break is one more advert,
    // provided no other recording kept it: up to 35 s always, up to 95 s when it is a standard advert length.
    private static List<(double Start, double End)> Without(IReadOnlyList<(double Start, double End)> keep,
        IReadOnlyList<(double Start, double End)> ads, Votes votes)
    {
        var left = Remove(keep, ads);
        return left.Where((range, i) =>
        {
            var length = range.End - range.Start;
            var standard = length <= 95 && Math.Abs(length - Math.Round(length / 15) * 15) <= 1.5;
            var between = i > 0 && i < left.Count - 1;
            var besideAd = ads.Any(ad => Math.Abs(ad.End - range.Start) < 0.1 || Math.Abs(ad.Start - range.End) < 0.1);
            return !(between && besideAd && (length <= 35 || standard) && !KeptElsewhere(votes, range.Start, range.End));
        }).ToList();
    }

    // One sloppy earlier cut keeps adverts too, so logo evidence outweighs a single vote.
    private static bool KeptElsewhere(Votes votes, double start, double end, int byAtLeast = 1)
    {
        var kept = 0;
        for (var i = Math.Max(0, (int)(start * FramesPerSecond)); i < Math.Min(votes.Kept.Length, (int)(end * FramesPerSecond)); i++)
            if (votes.Kept[i] >= byAtLeast && votes.Kept[i] > votes.Cut[i]) kept++;
        // A few seconds of a title card at the edge of a break do not make the whole break part of the show.
        return kept > Math.Max(3, (end - start) * 0.15) * FramesPerSecond;
    }

    private static bool[] Mark(IEnumerable<(double Start, double End)> keep, int length)
    {
        var marks = new bool[length];
        foreach (var (start, end) in keep)
            for (var i = Math.Max(0, (int)(start * FramesPerSecond)); i < Math.Min(length, (int)(end * FramesPerSecond)); i++) marks[i] = true;
        return marks;
    }
}
