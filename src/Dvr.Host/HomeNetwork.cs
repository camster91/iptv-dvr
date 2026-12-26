using System.Net;

namespace Dvr.Host;

// Who may reach the DVR when the owner opens it to other devices at home.
internal static class HomeNetwork
{
    // Addresses that only exist inside a home or office network.
    internal static bool Near(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal) return true;
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && address.GetAddressBytes() is var b &&
            (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    // A web page elsewhere can point its own name at a home address and then talk to the DVR as if it were that page.
    // So only an address, a name no outside website can have, or one the owner listed is accepted.
    internal static bool Name(string host, IReadOnlySet<string>? listed = null)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out _)) return true;
        if (listed?.Contains(host) == true) return true;
        return !host.Contains('.') || new[] { ".local", ".lan", ".home", ".internal", ".home.arpa", ".localdomain" }.Any(end => host.EndsWith(end, StringComparison.OrdinalIgnoreCase));
    }

    internal static IReadOnlySet<string> Listed(IConfiguration config) => new HashSet<string>((config["Dvr:AllowedHosts"] ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
}
