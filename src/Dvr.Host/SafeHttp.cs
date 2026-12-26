using System.Net;
using System.Net.Sockets;
using Dvr.Core;

namespace Dvr.Host;

internal static class SafeHttp
{
    public static async Task<HttpClient> CreateAsync(Uri uri, bool allowSyntheticLoopback, TimeSpan timeout, CancellationToken ct)
    {
        using var dns = CancellationTokenSource.CreateLinkedTokenSource(ct); dns.CancelAfter(TimeSpan.FromSeconds(10));
        IPAddress[] addresses;
        try { addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, dns.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new InvalidOperationException("source-dns-timeout"); }
        if (addresses.Length == 0) throw new InvalidOperationException("source-dns-empty");
        var allowed = addresses.Where(ip => allowSyntheticLoopback && IPAddress.IsLoopback(ip) || InputPolicy.MayConnect(ip)).ToArray();
        if (allowed.Length != addresses.Length || allowed.Length == 0) throw new InvalidOperationException("source-address-not-approved");
        var port = uri.IsDefaultPort ? (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80) : uri.Port;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (_, token) =>
            {
                Exception? last = null;
                foreach (var address in allowed)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try { await socket.ConnectAsync(new IPEndPoint(address, port), token); return new NetworkStream(socket, ownsSocket: true); }
                    catch (Exception ex) { last = ex; socket.Dispose(); }
                }
                throw new HttpRequestException("source-connect-failed", last);
            }
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
    }
}
