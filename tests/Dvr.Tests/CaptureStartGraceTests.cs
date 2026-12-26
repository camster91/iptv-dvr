using Dvr.Host;

// A zero-padding booking always connects a moment after the airing starts.
// A failed first connect or a first packet within the short startup grace
// is connection setup, not missing programme. Anything later stays honest.
internal static class CaptureStartGraceTests
{
    private static readonly DateTimeOffset Airing = new(2026, 12, 10, 19, 0, 0, TimeSpan.Zero);

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("start-grace-first-packet-within-grace-is-on-time", () =>
            Require(!CaptureStartGrace.IsLateStart(Airing.AddSeconds(1.5), Airing), "1.5 s first packet marked late"));
        yield return ("start-grace-first-packet-at-grace-edge-is-on-time", () =>
            Require(!CaptureStartGrace.IsLateStart(Airing + CaptureStartGrace.Window, Airing), "edge first packet marked late"));
        yield return ("start-grace-first-packet-after-grace-is-late", () =>
            Require(CaptureStartGrace.IsLateStart(Airing + CaptureStartGrace.Window + TimeSpan.FromMilliseconds(1), Airing), "late first packet accepted"));
        yield return ("start-grace-pre-roll-failure-is-setup", () =>
            Require(CaptureStartGrace.IsSetupFailure(Airing.AddSeconds(-3), Airing, sawMedia: true), "pre-roll failure counted as gap"));
        yield return ("start-grace-initial-rejection-within-grace-is-setup", () =>
            Require(CaptureStartGrace.IsSetupFailure(Airing.AddSeconds(0.9), Airing, sawMedia: false), "sub-second initial rejection counted as gap"));
        yield return ("start-grace-failure-after-media-is-gap", () =>
            Require(!CaptureStartGrace.IsSetupFailure(Airing.AddSeconds(2), Airing, sawMedia: true), "drop after media ignored"));
        yield return ("start-grace-initial-failure-after-grace-is-gap", () =>
            Require(!CaptureStartGrace.IsSetupFailure(Airing.AddSeconds(6), Airing, sawMedia: false), "long initial outage ignored"));
        yield return ("start-grace-window-is-five-seconds", () =>
            Require(CaptureStartGrace.Window == TimeSpan.FromSeconds(5), "grace window changed"));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
