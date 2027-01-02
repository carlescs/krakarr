using Krakarr.Core.Configuration;

namespace Krakarr.Downloads.Clients;

/// <summary>Translates paths between an external client, which may run in another container, and Krakarr.</summary>
public static class RemotePaths
{
    /// <summary>A path as the client sees it, as Krakarr sees it.</summary>
    public static string ToLocal(string remotePath, DownloadClientConnection connection) =>
        Translate(remotePath, connection.RemotePathPrefix, connection.LocalPathPrefix);

    /// <summary>A path as Krakarr sees it, as the client sees it.</summary>
    public static string ToRemote(string localPath, DownloadClientConnection connection) =>
        Translate(localPath, connection.LocalPathPrefix, connection.RemotePathPrefix);

    private static string Translate(string path, string? from, string? to)
    {
        if (string.IsNullOrWhiteSpace(from) || to is null || string.IsNullOrEmpty(path)) return path;

        var normalizedPath = path.Replace('\\', '/');
        var prefix = from.Replace('\\', '/').TrimEnd('/');
        if (normalizedPath.Equals(prefix, StringComparison.Ordinal)) return to;
        return normalizedPath.StartsWith(prefix + "/", StringComparison.Ordinal)
            ? to.TrimEnd('/', '\\') + "/" + normalizedPath[(prefix.Length + 1)..]
            : path;
    }
}
