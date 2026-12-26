using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Dvr.Core;

public enum RecordingOutcome { Growing, Finalizing, Complete, Partial, Failed, Cancelled }
public enum GapPrecision { Known, Estimated, Unknown }

public sealed record Gap(DateTimeOffset StartUtc, DateTimeOffset? EndUtc, GapPrecision Precision, string Cause);

public static class RecordingTruth
{
    public static RecordingOutcome Classify(bool hasPlayableMedia, bool publicationValidated, IReadOnlyCollection<Gap> gaps, bool coverageVerified)
    {
        if (!hasPlayableMedia) return RecordingOutcome.Failed;
        return publicationValidated && coverageVerified && gaps.Count == 0
            ? RecordingOutcome.Complete
            : RecordingOutcome.Partial;
    }
}

public sealed record RetentionState(
    RecordingOutcome Outcome,
    DateTimeOffset? FinishedAtUtc,
    bool Keep,
    bool ProducerActive,
    int PlaybackLeases,
    bool OwnedAndPublished,
    bool DeletionExecuting = false);

public static class RetentionPolicy
{
    public static readonly TimeSpan Age = TimeSpan.FromHours(1440);

    public static DateTimeOffset? ExpiresAt(RetentionState state) =>
        state.FinishedAtUtc is { } finish && state.Outcome is RecordingOutcome.Complete or RecordingOutcome.Partial
            ? finish + Age
            : null;

    public static bool IsEligible(RetentionState state, DateTimeOffset nowUtc) =>
        state.OwnedAndPublished && !state.Keep && !state.ProducerActive && state.PlaybackLeases == 0 &&
        !state.DeletionExecuting && ExpiresAt(state) is { } deadline && nowUtc >= deadline;
}

public sealed class IngestFence
{
    private readonly object gate = new();
    private long nextFence = 1;
    private Lease? current;

    public Lease? Current { get { lock (gate) return current; } }

    public Lease Acquire(Guid jobId, DateTimeOffset nowUtc)
    {
        lock (gate)
        {
            if (current is { Released: false }) throw new InvalidOperationException("one-ingest-busy");
            current = new Lease(Guid.NewGuid(), jobId, nextFence++, nowUtc, false, false);
            return current;
        }
    }

    public Lease MarkLocalClosed(Guid leaseId)
    {
        lock (gate)
        {
            if (current is null || current.Id != leaseId || current.Released) throw new InvalidOperationException("stale-ingest-fence");
            return current = current with { LocalClosed = true };
        }
    }

    public void Release(Guid leaseId)
    {
        lock (gate)
        {
            if (current is null || current.Id != leaseId || !current.LocalClosed) throw new InvalidOperationException("local-teardown-unverified");
            current = current with { Released = true };
        }
    }

    public sealed record Lease(Guid Id, Guid JobId, long Fence, DateTimeOffset AcquiredUtc, bool LocalClosed, bool Released);
}

public static partial class InputPolicy
{
    [GeneratedRegex("[\\r\\n\\0]", RegexOptions.CultureInvariant)]
    private static partial Regex ControlCharacters();

    // Both off unless the owner turns them on: links without encryption, and a provider in the owner's own network,
    // such as a tuner box or a playlist tool on another computer.
    public static bool AllowHttp { get; set; }
    public static bool AllowHomeNetwork { get; set; }

    public static Uri ParseSourceUrl(string input, bool allowSyntheticLoopback = false)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 4096 || ControlCharacters().IsMatch(input))
            throw new ArgumentException("invalid-source-url");
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("source-url-must-be-http-or-https");
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("source-url-userinfo-or-fragment-not-allowed");
        if (uri.Scheme == Uri.UriSchemeHttp && !AllowHttp && !(allowSyntheticLoopback && IsLoopbackHost(uri.Host)))
            throw new ArgumentException("source-url-requires-https");
        if (!allowSyntheticLoopback && !AllowHomeNetwork && IsLoopbackHost(uri.Host))
            throw new ArgumentException("source-url-private-address-not-approved");
        return uri;
    }

    // Home addresses can be allowed. Addresses that are never a provider stay out: link-local ones (cloud servers keep
    // their keys behind 169.254.169.254), multicast and "any".
    public static bool MayConnect(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (!IsForbiddenAddress(address)) return true;
        if (!AllowHomeNetwork) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return address.GetAddressBytes() is var b && (b[0] is 10 or 127 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168);
        return address.Equals(IPAddress.IPv6Loopback) || address.GetAddressBytes()[0] is 0xfc or 0xfd;
    }

    public static bool IsForbiddenAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast)
            return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10 || b[0] == 127 || b[0] == 0 || (b[0] == 169 && b[1] == 254) ||
                   (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || b[0] >= 224;
        }
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.GetAddressBytes()[0] is 0xfc or 0xfd;
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
}

public static class SecretHash
{
    public static string Token(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string NewToken(int bytes = 32) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes));
}

public static class XmlTvTime
{
    private static readonly string[] Formats = ["yyyyMMddHHmmss zzz", "yyyyMMddHHmm zzz"];

    public static DateTimeOffset ParseUtc(string value)
    {
        var normalized = Regex.Replace(value.Trim(), @" ([+-]\d{2})(\d{2})$", " $1:$2", RegexOptions.CultureInvariant);
        if (!DateTimeOffset.TryParseExact(normalized, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            throw new FormatException("xmltv-timestamp-requires-numeric-offset");
        return parsed.ToUniversalTime();
    }
}

public static class SchedulePlanner
{
    public const int MaximumPaddingSeconds = 3600;

    public static void ValidatePadding(int prePaddingSeconds, int postPaddingSeconds)
    {
        if (prePaddingSeconds is < 0 or > MaximumPaddingSeconds) throw new ArgumentOutOfRangeException(nameof(prePaddingSeconds));
        if (postPaddingSeconds is < 0 or > MaximumPaddingSeconds) throw new ArgumentOutOfRangeException(nameof(postPaddingSeconds));
    }

    public static (long StartMs, long EndMs) PaddedWindow(long startMs, long endMs, int prePaddingSeconds, int postPaddingSeconds)
    {
        ValidatePadding(prePaddingSeconds, postPaddingSeconds);
        if (endMs <= startMs) throw new ArgumentException("programme-window-invalid");
        return (checked(startMs - prePaddingSeconds * 1000L), checked(endMs + postPaddingSeconds * 1000L));
    }

    public static bool Conflicts(DateTimeOffset aStart, DateTimeOffset aEnd, DateTimeOffset bStart, DateTimeOffset bEnd) =>
        aStart < bEnd && bStart < aEnd;
}

public static partial class EpisodeIdentity
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{1,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex DdProgid();
    [GeneratedRegex(@"^\d+(?:\.\d+){0,2}(?:/\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex XmlTvNs();

    public static string? Parse(string? system, string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized) || normalized.Length > 128) return null;
        return system?.ToLowerInvariant() switch
        {
            "dd_progid" when DdProgid().IsMatch(normalized) => "dd_progid:" + normalized,
            "xmltv_ns" when XmlTvNs().IsMatch(normalized) => "xmltv_ns:" + normalized,
            _ => null
        };
    }
}
