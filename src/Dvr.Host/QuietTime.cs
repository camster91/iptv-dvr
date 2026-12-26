namespace Dvr.Host;

// Cutting ads, joining, shrinking and checking read whole files from the recording drive and work the processor hard,
// so they start only while nothing is recorded or about to be.
internal static class QuietTime
{
    // A DVR that records around the clock still gets its recordings finished.
    internal const long MostWaitMs = 6 * 3_600_000L;

    internal static bool Now(DvrStore store, long now) => store.Db.Scalar<long>(
        "SELECT EXISTS(SELECT 1 FROM jobs WHERE state IN ('recording','finalizing') OR (state='scheduled' AND start_ms BETWEEN ? AND ?))", now - 3_600_000, now + 600_000) == 0;

    // Work on a recording that finished before this moment may start now.
    internal static long Before(DvrStore store, long now) => Now(store, now) ? long.MaxValue : now - MostWaitMs;
}
