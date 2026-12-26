using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Xml;

namespace Dvr.Host;

internal static class ImportFailure
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "source-not-found", "playlist-not-configured", "epg-not-configured", "playlist-empty",
        "source-dns-timeout", "source-dns-empty", "source-address-not-approved",
        "metadata-too-large", "metadata-header-timeout", "metadata-body-timeout",
        "guide-processing-timeout", "guide-programme-limit", "guide-incomplete-xml", "guide-nearly-empty", "source-http-rejected",
        "playlist-entry-limit", "playlist-metadata-limit", "playlist-metadata-invalid",
        "feed-guide-ambiguous", "feed-identity-ambiguous", "feed-legacy-secret-unavailable",
        "catalog-identity-key-unavailable", "guide-metadata-limit", "guide-projection-ambiguous",
        "guide-airing-unavailable"
    };

    internal static string Code(Exception exception)
    {
        if (exception is InvalidOperationException && Known.Contains(exception.Message)) return exception.Message;
        if (exception is HttpRequestException http)
        {
            if (http.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return "source-auth-rejected";
            if (http.StatusCode is not null) return "source-http-rejected";
            if (http.HttpRequestError == HttpRequestError.NameResolutionError) return "source-dns-failed";
            if (http.HttpRequestError == HttpRequestError.SecureConnectionError) return "source-tls-failed";
            return "source-connect-failed";
        }
        if (exception is XmlException) return "guide-invalid-xml";
        if (exception is OperationCanceledException) return "import-cancelled";
        if (exception is SocketException) return "source-dns-failed";
        if (exception is AuthenticationException) return "source-tls-failed";
        if (exception is ArgumentException or FormatException) return "source-configuration-invalid";
        if (exception is IOException) return "metadata-read-failed";
        return "import-failed";
    }
}
