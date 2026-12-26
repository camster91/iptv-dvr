namespace Dvr.Host;

internal sealed record AutomaticGuideRefreshActor(string UserId, long AuthVersion);
internal sealed record AutomaticGuideRefreshCandidate(string SourceId, long SourceVersion, long LastImportMs, long? NextRetryMs, string? LastCode);
internal sealed record AutomaticGuideRefreshOptions(bool Enabled, int IntervalHours, long StartupGraceMs)
{
    internal long IntervalMs => IntervalHours * AutomaticGuideRefreshPolicy.HourMs;
}

internal static class AutomaticGuideRefreshPolicy
{
    internal const long HourMs = 60L * 60 * 1000;
    internal const long MinimumTimestampMs = -62135596800000;
    internal const long MaximumTimestampMs = 253402300799999;
    internal static int IntervalHours(int configured) => Math.Clamp(configured, 6, 24);
    internal static long Cutoff(long nowMs, int intervalHours)
    {
        var interval = IntervalHours(intervalHours) * HourMs;
        return nowMs <= interval ? long.MinValue : nowMs - interval;
    }
    internal static long RetryAt(long nowMs, int intervalHours)
    {
        var delay = Math.Clamp(IntervalHours(intervalHours) * HourMs / 4, 15L * 60 * 1000, 6L * HourMs);
        return nowMs > long.MaxValue - delay ? long.MaxValue : nowMs + delay;
    }
}

internal static class AutomaticGuideRefreshCodes
{
    private static readonly HashSet<string> Finite = new(StringComparer.Ordinal)
    {
        "automatic-refresh-precondition-changed", "machine-actor-revoked", "machine-command-outcome-unknown",
        "metadata-refresh-busy", "metadata-refresh-cancelled", "metadata-refresh-timeout",
        "provider-not-found", "provider-disabled", "provider-version-changed", "provider-id-invalid", "provider-version-invalid",
        "source-not-found", "playlist-not-configured", "epg-not-configured", "playlist-empty",
        "source-dns-timeout", "source-dns-empty", "source-address-not-approved", "metadata-too-large",
        "metadata-header-timeout", "metadata-body-timeout", "guide-processing-timeout", "guide-programme-limit",
        "source-http-rejected", "playlist-entry-limit", "playlist-metadata-limit", "playlist-metadata-invalid",
        "feed-guide-ambiguous", "feed-identity-ambiguous", "feed-legacy-secret-unavailable",
        "catalog-identity-key-unavailable", "guide-metadata-limit", "guide-projection-ambiguous",
        "guide-airing-unavailable", "source-auth-rejected", "source-dns-failed", "source-tls-failed",
        "source-connect-failed", "guide-invalid-xml", "guide-incomplete-xml", "guide-nearly-empty", "import-cancelled", "source-configuration-invalid",
        "metadata-read-failed", "import-failed"
    };
    internal static bool IsFinite(string? code) => code is not null && Finite.Contains(code);
    internal static string SafeFinite(string? code) => IsFinite(code) ? code! : "import-failed";
}
