namespace Krakarr.Downloads.Clients;

/// <summary>The HTTP client for the APIs of external download clients. It keeps no cookies and follows no redirects.</summary>
public static class DownloadClientHttp
{
    public const string ClientName = "downloadclients";

    internal static SocketsHttpHandler CreateHandler() => new() { UseCookies = false, AllowAutoRedirect = false };
}
