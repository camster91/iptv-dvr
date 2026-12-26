using System.Numerics;

namespace Dvr.Host;

// Compares recordings by sound. Each 40 ms of audio becomes a 32-bit pattern (which of 33 pitch bands
// are getting louder relative to their neighbour), so the same advert matches across recordings even
// when it was re-encoded, and different audio does not. Purely arithmetic: same input, same answer.
internal static class AudioFingerprint
{
    internal const int SampleRate = 8000, Hop = 320, FramesPerSecond = SampleRate / Hop;
    private const int Window = 4096, Bands = 33;
    private const int VerifyFrames = 3 * FramesPerSecond, StepFrames = FramesPerSecond / 2;
    // Unrelated audio differs in about half of all bits. 0.30 leaves a wide margin on both sides.
    private const double MaxBitError = 0.30;
    private const int MaxPositionsPerPattern = 64;

    internal readonly record struct Match(int Start, int End, int Offset);

    // Zero marks a frame that is silent and must not be matched.
    internal static uint[] Compute(ReadOnlySpan<short> pcm)
    {
        if (pcm.Length < Window) return [];
        var count = (pcm.Length - Window) / Hop + 1;
        var result = new uint[count];
        var hann = new double[Window];
        for (var i = 0; i < Window; i++) hann[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Window);
        var edges = new int[Bands + 1];
        for (var b = 0; b <= Bands; b++) edges[b] = (int)Math.Round(300 * Math.Pow(3000.0 / 300, (double)b / Bands) * Window / SampleRate);
        var twiddle = new Complex[Window / 2];
        for (var i = 0; i < twiddle.Length; i++) twiddle[i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * i / Window);
        var buffer = new Complex[Window];
        double[] previous = new double[Bands], current = new double[Bands];
        for (var frame = 0; frame < count; frame++)
        {
            var samples = pcm.Slice(frame * Hop, Window);
            double energy = 0;
            for (var i = 0; i < Window; i++)
            {
                energy += (double)samples[i] * samples[i];
                buffer[i] = new Complex(samples[i] * hann[i], 0);
            }
            Transform(buffer, twiddle);
            for (var b = 0; b < Bands; b++)
            {
                double sum = 0;
                for (var k = edges[b]; k < Math.Max(edges[b + 1], edges[b] + 1); k++)
                    sum += buffer[k].Real * buffer[k].Real + buffer[k].Imaginary * buffer[k].Imaginary;
                current[b] = sum;
            }
            uint bits = 0;
            if (frame > 0 && energy / Window > 30 * 30)
                for (var b = 0; b < Bands - 1; b++)
                    if (current[b] - current[b + 1] - (previous[b] - previous[b + 1]) > 0) bits |= 1u << b;
            result[frame] = bits;
            (previous, current) = (current, previous);
        }
        return result;
    }

    internal static Dictionary<uint, List<int>> Index(uint[] frames)
    {
        var index = new Dictionary<uint, List<int>>(frames.Length);
        for (var i = 0; i < frames.Length; i++)
        {
            if (frames[i] == 0) continue;
            if (!index.TryGetValue(frames[i], out var list)) index[frames[i]] = list = [];
            if (list.Count < MaxPositionsPerPattern) list.Add(i);
        }
        return index;
    }

    // Stretches of `query` that also occur in `other`. Offset = position in other - position in query.
    internal static List<Match> FindMatches(uint[] query, uint[] other, Dictionary<uint, List<int>> otherIndex, int minimumFrames)
    {
        var matches = new List<Match>();
        var checkedUntil = new Dictionary<int, int>();
        for (var q = 0; q < query.Length; q++)
        {
            if (query[q] == 0 || !otherIndex.TryGetValue(query[q], out var positions)) continue;
            foreach (var position in positions)
            {
                var offset = position - q;
                // Neighbouring offsets are the same alignment, a fraction of a frame apart.
                if (Covered(offset) || Covered(offset - 1) || Covered(offset + 1)) continue;
                var start = q - VerifyFrames / 2;
                if (BitError(query, other, offset, start, start + VerifyFrames) > MaxBitError) continue;
                var end = start + VerifyFrames;
                while (BitError(query, other, offset, start - StepFrames, start) <= MaxBitError) start -= StepFrames;
                while (BitError(query, other, offset, end, end + StepFrames) <= MaxBitError) end += StepFrames;
                checkedUntil[offset] = end;
                // The first 3-second look may reach over the edge into different sound; pull both edges back.
                while (end - start > StepFrames && BitError(query, other, offset, start, start + StepFrames) > MaxBitError) start += StepFrames / 4;
                while (end - start > StepFrames && BitError(query, other, offset, end - StepFrames, end) > MaxBitError) end -= StepFrames / 4;
                if (end - start >= minimumFrames) matches.Add(new(start, end, offset));
            }
            bool Covered(int offset) => checkedUntil.TryGetValue(offset, out var until) && until > q;
        }
        return matches;
    }

    private static double BitError(uint[] a, uint[] b, int offset, int start, int end)
    {
        if (start < 0 || end > a.Length || start + offset < 0 || end + offset > b.Length) return 1;
        int errors = 0, compared = 0;
        for (var i = start; i < end; i++)
        {
            if (a[i] == 0 || b[i + offset] == 0) continue;
            errors += BitOperations.PopCount(a[i] ^ b[i + offset]);
            compared++;
        }
        return compared < (end - start) / 2 ? 1 : errors / (32.0 * compared);
    }

    private static void Transform(Complex[] data, Complex[] twiddle)
    {
        var n = data.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }
        for (var length = 2; length <= n; length <<= 1)
        {
            int half = length >> 1, stride = n / length;
            for (var i = 0; i < n; i += length)
                for (var k = 0; k < half; k++)
                {
                    var odd = data[i + k + half] * twiddle[k * stride];
                    var even = data[i + k];
                    data[i + k] = even + odd;
                    data[i + k + half] = even - odd;
                }
        }
    }
}
