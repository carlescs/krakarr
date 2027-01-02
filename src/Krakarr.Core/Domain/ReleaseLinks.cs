using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

namespace Krakarr.Core.Domain;

/// <summary>A search result as the API returns it, around a release.</summary>
public interface IReleaseRow<out TSelf>
{
    ReleaseInfo Release { get; }
    TSelf WithRelease(ReleaseInfo release);
}

/// <summary>
/// Keeps the links of search results on the server: they often carry the indexer's API key or a tracker passkey. Responses
/// hold an encrypted, expiring <see cref="ReleaseInfo.LinkToken"/> instead, which grabbing the release turns back into the
/// links. Nothing is remembered here, so tokens survive restarts and work on both instances of a rolling update.
/// </summary>
public sealed partial class ReleaseLinks(IDataProtectionProvider protection)
{
    public const string Purpose = "Krakarr.ReleaseLinks.v1";

    /// <summary>How long a search result can be grabbed.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public sealed record Links(string? DownloadUrl, string? MagnetUrl);

    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    /// <summary>The release as responses show it, without anything that may hold a secret.</summary>
    public ReleaseInfo Hide(ReleaseInfo release) => release with
    {
        Guid = PublicId(release.Guid),
        DownloadUrl = null,
        MagnetUrl = null,
        InfoUrl = release.InfoUrl != release.DownloadUrl && IsPublicLink(release.InfoUrl) ? release.InfoUrl : null,
        LinkToken = string.IsNullOrEmpty(release.DownloadUrl) && string.IsNullOrEmpty(release.MagnetUrl)
            ? null
            : _protector.Protect(JsonSerializer.Serialize(new Links(release.DownloadUrl, release.MagnetUrl)), Lifetime),
    };

    public IEnumerable<T> Hide<T>(IEnumerable<T> rows) where T : IReleaseRow<T> => rows.Select(r => r.WithRelease(Hide(r.Release)));

    /// <summary>The release with its links back. One without a token is returned as it is: API clients may send links of their own.</summary>
    /// <exception cref="InvalidOperationException">The token has expired or isn't one of ours.</exception>
    public ReleaseInfo Restore(ReleaseInfo release)
    {
        if (string.IsNullOrEmpty(release.LinkToken)) return release;
        try
        {
            var links = JsonSerializer.Deserialize<Links>(_protector.Unprotect(release.LinkToken))!;
            return release with { DownloadUrl = links.DownloadUrl, MagnetUrl = links.MagnetUrl, LinkToken = null };
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("This search result has expired. Search again.", ex);
        }
    }

    /// <summary>Identifies a release in responses. Guids are often the download link, so they are hashed.</summary>
    public static string PublicId(string guid) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(guid)).AsSpan(0, 16));

    /// <summary>
    /// A web page address without credentials as far as can be told: no user info, no parameter named like a key and nothing
    /// that looks like one (a long run of letters and digits). When in doubt the link is left out.
    /// </summary>
    private static bool IsPublicLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.UserInfo.Length == 0
        && Uri.UnescapeDataString(uri.PathAndQuery + uri.Fragment) is var rest
        && !SecretParameter().IsMatch(rest)
        && !KeyLike().IsMatch(rest);

    [GeneratedRegex(@"[?&#;][^=&]*(key|pass|token|auth|secret|sid|session|pid|uid)[^=&]*=", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex SecretParameter();

    [GeneratedRegex("[A-Za-z0-9]{16,}", RegexOptions.NonBacktracking)]
    private static partial Regex KeyLike();
}
