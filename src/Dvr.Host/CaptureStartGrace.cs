namespace Dvr.Host;

// Bookings without pre-padding connect a moment after the airing starts, and some
// providers reject the very first request before a retry succeeds. Treat media that
// begins within this short grace as an on-time start, and a connect failure before any
// media within it as setup rather than a programme gap. Later starts and any drop after
// media has arrived still mark the recording partial.
internal static class CaptureStartGrace
{
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    internal static bool IsLateStart(DateTimeOffset firstPacketAt, DateTimeOffset airingStart) =>
        firstPacketAt > airingStart + Window;

    internal static bool IsSetupFailure(DateTimeOffset attemptEnded, DateTimeOffset airingStart, bool sawMedia) =>
        attemptEnded <= airingStart || (!sawMedia && attemptEnded <= airingStart + Window);
}
