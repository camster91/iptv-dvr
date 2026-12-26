namespace Dvr.Host;

// Short, exact H.264 payload signatures from the provider's repeating
// "Channel temporarily unavailable" card. Two independent matches from the
// same keyframe are required. Re-encoded cards are deliberately unclassified.
internal sealed class KnownProviderSlate
{
    internal const string Code = "known-provider-slate";
    private static readonly byte[][][] Keyframes =
    [
        Signatures("43BB2E91B79A04B6D07DAA3FA7781650", "882CAA68BD6C1E3141A5B55E88A7FCC3", "2D2A86E19C63EC5D3A205BD42BD90FA4"),
        Signatures("D4EC1740703E0169AE24DC7E2555B1CC", "43559811B64B5B419020F3826FB66A3F", "4005F0EEB0E8994A19BB0C0015F6AE93"),
        Signatures("D37010911E811EFF2DDF247C66DBD867", "0770952945131A448937B9D27C9B11A3", "3BCCC3127A4F083912F2A2EA2545B6DF")
    ];
    private readonly byte[] window = new byte[16384];
    private int used;

    private static byte[][] Signatures(params string[] hex) => hex.Select(Convert.FromHexString).ToArray();

    internal bool Observe(ReadOnlySpan<byte> input)
    {
        while (!input.IsEmpty)
        {
            int count = Math.Min(window.Length - used, input.Length);
            input[..count].CopyTo(window.AsSpan(used));
            used += count;
            input = input[count..];
            if (used < window.Length) continue;
            foreach (var frame in Keyframes)
            {
                int hits = 0;
                foreach (var signature in frame)
                    if (window.AsSpan().IndexOf(signature) >= 0 && ++hits == 2) return true;
            }
            used = window.Length / 2;
            window.AsSpan(used).CopyTo(window);
        }
        return false;
    }
}
