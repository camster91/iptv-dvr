using System.Net;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Dvr.Host;

/// <summary>
/// Opt-in origin reconstruction for a loopback reverse proxy. Forwarding never
/// authenticates a user, changes the connection peer, or bypasses CSRF checks.
/// The loopback proxy must overwrite client-supplied forwarding headers.
/// </summary>
internal sealed class ProxyOrigin
{
    private static readonly object TrustedPublicProxyKey = new();

    internal static bool IsTrustedPublicProxy(HttpContext context) =>
        context.Items.TryGetValue(TrustedPublicProxyKey, out var marker) && marker is true;

    private readonly string? publicHost;
    private readonly HostString publicAuthority;
    private readonly bool home;
    private readonly IReadOnlySet<string>? listed;

    public ProxyOrigin(string? configuredOrigin, bool home = false, IReadOnlySet<string>? listed = null)
    {
        this.home = home; this.listed = listed;
        if (string.IsNullOrEmpty(configuredOrigin)) return;

        const string prefix = "https://";
        if (!configuredOrigin.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw InvalidConfiguration();

        var authority = configuredOrigin[prefix.Length..];
        if (authority.EndsWith("/", StringComparison.Ordinal)) authority = authority[..^1];
        if (!TryAuthority(authority, out var hostname, out var port) ||
            (port.HasValue && port != 443) || !IsDnsName(hostname) ||
            hostname.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            hostname.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(configuredOrigin, UriKind.Absolute, out var uri) ||
            uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !string.Equals(uri.Host, hostname, StringComparison.OrdinalIgnoreCase))
            throw InvalidConfiguration();

        publicHost = hostname.ToLowerInvariant();
        publicAuthority = new HostString(publicHost);
    }

    public bool TryApply(HttpContext context)
    {
        context.Items.Remove(TrustedPublicProxyKey);
        var request = context.Request;
        var headers = request.Headers;
        var hasForwarding = false;
        foreach (var name in headers.Keys)
        {
            if (name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)) return false;
            if (!name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) continue;
            hasForwarding = true;
            // X-Forwarded-For is deliberately ignored, never used as the peer.
            if (!name.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("X-Forwarded-Proto", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("X-Forwarded-Host", StringComparison.OrdinalIgnoreCase)) return false;
        }

        if (!SingleValue(headers.Host, out var rawHost) ||
            !TryAuthority(rawHost, out var hostname, out var port)) return false;

        var localHost = hostname.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            hostname == "127.0.0.1" || hostname == "[::1]";
        var peer = context.Connection.RemoteIpAddress;
        // Open to other devices means at home or on the owner's VPN. A port forwarded on the router stays shut.
        if (!hasForwarding) return (!home || HomeNetwork.Near(peer)) && (localHost || home && HomeNetwork.Name(hostname, listed));

        // Validate the socket peer before modifying any request properties.
        if (publicHost is null || peer is null || !IPAddress.IsLoopback(peer)) return false;
        if (!SingleValue(headers["X-Forwarded-Proto"], out var scheme) || scheme != "https") return false;

        var rawPublicHost = IsPublicAuthority(hostname, port);
        if (!localHost && !rawPublicHost) return false;

        if (headers.ContainsKey("X-Forwarded-Host"))
        {
            if (!SingleValue(headers["X-Forwarded-Host"], out var forwardedHost) ||
                !TryAuthority(forwardedHost, out var forwardedHostname, out var forwardedPort) ||
                !IsPublicAuthority(forwardedHostname, forwardedPort)) return false;
        }
        else if (!rawPublicHost)
        {
            return false;
        }

        request.Scheme = "https";
        request.Host = publicAuthority;
        context.Items[TrustedPublicProxyKey] = true;
        return true;
    }

    private bool IsPublicAuthority(string hostname, int? port) =>
        string.Equals(hostname, publicHost, StringComparison.OrdinalIgnoreCase) &&
        (!port.HasValue || port == 443);

    private static bool SingleValue(StringValues values, out string value)
    {
        value = values.Count == 1 ? values[0] ?? "" : "";
        return value.Length > 0 && !value.Contains(',');
    }

    private static bool TryAuthority(string value, out string hostname, out int? port)
    {
        hostname = "";
        port = null;
        if (value.Length == 0) return false;
        foreach (var c in value)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c > 127 ||
                c is '/' or '\\' or '?' or '#' or '@' or ',' or '%') return false;

        int separator;
        if (value.StartsWith("[", StringComparison.Ordinal))
        {
            var closing = value.IndexOf(']');
            if (closing < 0 || value[..(closing + 1)] != "[::1]") return false;
            hostname = value[..(closing + 1)];
            if (closing == value.Length - 1) return true;
            separator = closing + 1;
            if (value[separator] != ':') return false;
        }
        else
        {
            separator = value.IndexOf(':');
            hostname = separator < 0 ? value : value[..separator];
            if (!IsDnsName(hostname)) return false;
            if (separator < 0) return true;
        }

        var portText = value[(separator + 1)..];
        if (portText.Length == 0) return false;
        foreach (var c in portText) if (c is < '0' or > '9') return false;
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number is < 1 or > 65535 ||
            portText != number.ToString(CultureInfo.InvariantCulture)) return false;
        port = number;
        return true;
    }

    private static bool IsDnsName(string hostname)
    {
        if (hostname.Length is < 1 or > 253) return false;
        foreach (var label in hostname.Split('.'))
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            foreach (var c in label)
                if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-')) return false;
        }
        return true;
    }

    private static InvalidOperationException InvalidConfiguration() =>
        new("invalid-public-origin: expected an absolute HTTPS DNS origin on port 443 without credentials, path, query, fragment, or loopback hostname");
}
