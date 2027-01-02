using System.Text.RegularExpressions;
using Krakarr.Core.Domain;

namespace Krakarr.Downloads;

/// <summary>
/// Keeps tracker passkeys out of <see cref="TorrentDetails"/>. Private trackers put them in the announce address (its path,
/// its query string or even the host name), so only plain addresses such as <c>udp://tracker.example:1337/announce</c> are
/// shown whole.
/// </summary>
public static partial class TorrentPrivacy
{
    private const string Hidden = "…";

    /// <summary>Shortest run of letters and digits that is taken for a key when it has a digit.</summary>
    private const int KeyLength = 16;

    /// <summary>The details as responses show them.</summary>
    public static TorrentDetails Hide(TorrentDetails details) => details with
    {
        MagnetUri = details.IsPrivate == true ? null : Magnet(details.MagnetUri), // useless without its tracker
        Comment = Text(details.Comment),
        WebSeeds = details.WebSeeds.Select(Link).ToList(),
        Trackers = details.Trackers.Select(t => t with { Url = Tracker(t.Url), Message = Text(t.Message) }).ToList(),
    };

    /// <summary>An announce address, without what may hold a passkey. The "** [DHT] **" pseudo-trackers stay.</summary>
    private static string Tracker(string url)
    {
        if (url.StartsWith("** [", StringComparison.Ordinal)) return url;
        return IsPlainTracker(url) ? url : HostOnly(url);
    }

    private static bool IsPlainTracker(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && uri.AbsolutePath is "" or "/" or "/announce"
        && PublicHost(uri) == uri.Host;

    private static string HostOnly(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return Hidden;
        var port = uri.IsDefaultPort || uri.Port < 0 ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme}://{PublicHost(uri)}{port}/{Hidden}";
    }

    private static string PublicHost(Uri uri) => uri.HostNameType == UriHostNameType.Dns
        ? string.Join('.', uri.Host.Split('.').Select(label => IsKeyLike(label) ? Hidden : label))
        : uri.Host;

    private static string Link(string url) => ReleaseLinks.IsPublicLink(url) ? url : HostOnly(url);

    /// <summary>The magnet link with the torrent's hashes and name, and only those trackers that hold no passkey.</summary>
    private static string? Magnet(string? magnet)
    {
        const string Prefix = "magnet:?";
        if (magnet is null || !magnet.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return null;
        return Prefix + string.Join('&', magnet[Prefix.Length..].Split('&').Where(p =>
        {
            var (name, value) = p.IndexOf('=') is > 0 and var i ? (p[..i], p[(i + 1)..]) : (p, string.Empty);
            return name.Split('.')[0].ToLowerInvariant() switch
            {
                "xt" or "dn" or "xl" => true,
                "tr" => IsPlainTracker(Uri.UnescapeDataString(value)),
                _ => false,
            };
        }));
    }

    /// <summary>Free text from the tracker or the torrent's maker, without links that hold credentials and without keys.</summary>
    private static string? Text(string? text) => text is null ? null : LinkOrWord().Replace(text, m => Clean(m.Value));

    private static string Clean(string match)
    {
        if (match.Contains("://", StringComparison.Ordinal)) return Link(match);
        return IsKeyLike(match) ? Hidden : match;
    }

    private static bool IsKeyLike(string word) => word.Length >= KeyLength && word.Any(char.IsAsciiDigit);

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9+.-]*://[^\s""'<>]+|[A-Za-z0-9]{16,}", RegexOptions.NonBacktracking)]
    private static partial Regex LinkOrWord();
}
