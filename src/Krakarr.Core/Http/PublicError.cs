using System.Net.Sockets;

namespace Krakarr.Core.Http;

/// <summary>
/// Turns an exception into text that is safe to send to the client. Messages Krakarr wrote itself are kept; those of the
/// runtime name paths, internal hosts or ports, so they are replaced with what went wrong in plain words.
/// </summary>
public static class PublicError
{
    /// <summary>HResult of an <see cref="IOException"/> created with only a message, i.e. by Krakarr rather than by the system.</summary>
    private const int GenericIoError = unchecked((int)0x80131620);

    public static string Describe(Exception ex) => ex switch
    {
        ResponseTooLargeException => ex.Message,
        HttpRequestException http => DescribeHttp(http),
        OperationCanceledException => "timed out",
        UnauthorizedAccessException => "permission denied",
        FileNotFoundException or DirectoryNotFoundException => "file or folder not found",
        PathTooLongException => "the path is too long",
        IOException io => DescribeIo(io),
        _ => ex.Message,
    };

    private static string DescribeHttp(HttpRequestException ex)
    {
        if (ex.StatusCode is not null) return ex.Message;
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is BlockedAddressException) return inner.Message;
            if (inner is SocketException socket && DescribeSocket(socket.SocketErrorCode) is { } reason) return reason;
        }

        return ex.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "host name not found",
            HttpRequestError.ConnectionError => "could not connect",
            HttpRequestError.SecureConnectionError => "the HTTPS connection failed (check the certificate and whether the address uses https://)",
            HttpRequestError.ProxyTunnelError => "the proxy refused the connection",
            HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse => "the connection was closed or the answer was not valid HTTP",
            _ => "the request failed",
        };
    }

    private static string? DescribeSocket(SocketError error) => error switch
    {
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "host name not found",
        SocketError.ConnectionRefused => "connection refused",
        SocketError.TimedOut => "timed out",
        SocketError.HostUnreachable or SocketError.NetworkUnreachable => "host unreachable",
        SocketError.ConnectionReset => "the connection was closed",
        _ => null,
    };

    /// <summary>The errno (Linux) or Win32 code the system reported; anything else is a message of Krakarr's own.</summary>
    private static string DescribeIo(IOException ex) => ex.HResult == GenericIoError
        ? ex.Message
        : (ex.HResult & 0xFFFF, OperatingSystem.IsWindows()) switch
        {
            (28, false) or (112, true) => "the disk is full",
            (30, false) or (19, true) => "the file system is read-only",
            (16 or 26, false) or (32 or 33, true) => "the file is in use",
            (17, false) or (80 or 183, true) => "it already exists",
            (39, false) or (145, true) => "the folder is not empty",
            (122, false) => "the disk quota is used up",
            var (code, _) => $"the disk reported an error (code {code})",
        };
}
