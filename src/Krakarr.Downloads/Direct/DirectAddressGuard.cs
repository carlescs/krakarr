using System.Net;
using System.Net.Sockets;

namespace Krakarr.Downloads.Direct;

/// <summary>
/// Keeps direct downloads away from addresses only this machine should reach: loopback services (Krakarr's neighbours in
/// the container, admin ports) and link-local ones such as the cloud metadata service. The user picks the address, and a
/// redirect or DNS answer can change it, so every connection is checked as it is made. The local network is allowed: a
/// NAS or seedbox there is a normal source.
/// </summary>
public static class DirectAddressGuard
{
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, // DirectSource follows redirects, so credentials stay with their server
        AutomaticDecompression = DecompressionMethods.None, // ranges count the bytes as sent
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        ConnectCallback = ConnectAsync,
    };

    public static bool IsBlocked(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.Equals(IPAddress.IPv6Any);
        }

        Span<byte> b = stackalloc byte[4];
        address.TryWriteBytes(b, out _);
        return b[0] == 0 || (b[0] == 169 && b[1] == 254) || b[0] >= 224; // "this" network, link-local, multicast and reserved
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        IPAddress[] addresses = IPAddress.TryParse(endpoint.Host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(endpoint.Host, ct);

        // A different host than asked for is the proxy the admin configured, which may well run on this machine.
        var viaProxy = context.InitialRequestMessage.RequestUri is { } target
            && !(string.Equals(target.IdnHost.Trim('[', ']'), endpoint.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) && target.Port == endpoint.Port);
        if (!viaProxy) addresses = Array.FindAll(addresses, a => !IsBlocked(a));
        if (addresses.Length == 0)
        {
            throw new DirectDownloadException(DirectFailure.Fatal, $"{endpoint.Host} is an address of this machine, which direct downloads may not use");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
