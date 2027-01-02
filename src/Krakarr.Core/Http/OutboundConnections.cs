using System.Net;
using System.Net.Sockets;

namespace Krakarr.Core.Http;

/// <summary>A request was about to reach an address Krakarr never needs, such as a cloud metadata service.</summary>
public sealed class BlockedAddressException() : Exception("the address is link-local, which Krakarr doesn't connect to");

/// <summary>
/// Connections to addresses that come from settings or from a tracker's answers. Link-local addresses are refused: cloud
/// metadata services (169.254.169.254), which hand out credentials, live there, and no indexer does. Loopback and private
/// addresses stay reachable, because Prowlarr and Jackett normally run there.
/// </summary>
public static class OutboundConnections
{
    /// <summary>A handler that checks each address it connects to (after DNS, so a host name can't hide one) and follows no redirects.</summary>
    public static SocketsHttpHandler CreateHandler() => new() { AllowAutoRedirect = false, ConnectCallback = ConnectAsync };

    public static bool IsBlocked(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return address.IsIPv6LinkLocal;
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out _) && bytes[0] == 169 && bytes[1] == 254;
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var resolved = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        var allowed = Array.FindAll(resolved, a => !IsBlocked(a));
        if (allowed.Length == 0 && resolved.Length > 0) throw new BlockedAddressException();

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
