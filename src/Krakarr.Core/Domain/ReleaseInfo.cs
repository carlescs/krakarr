namespace Krakarr.Core.Domain;

/// <summary>
/// A release as returned by an indexer search or RSS feed. Its links may hold the indexer's API key or a passkey, so
/// responses only carry it after <see cref="ReleaseLinks.Hide(ReleaseInfo)"/>.
/// </summary>
public sealed record ReleaseInfo
{
    public required string Title { get; init; }
    public required string Guid { get; init; }
    public string? DownloadUrl { get; init; }
    public string? MagnetUrl { get; init; }
    /// <summary>In responses, and sent back to grab the release: stands for the links (see <see cref="ReleaseLinks"/>).</summary>
    public string? LinkToken { get; init; }
    public string? InfoHash { get; init; }
    public string? InfoUrl { get; init; }
    public long Size { get; init; }
    public int? Seeders { get; init; }
    public int? Peers { get; init; }
    public DateTimeOffset? PublishDate { get; init; }
    public int? ImdbId { get; init; }
    public int? TmdbId { get; init; }
    public int? TvdbId { get; init; }
    public IReadOnlyList<int> Categories { get; init; } = [];
    public int IndexerId { get; init; }
    public string IndexerName { get; init; } = string.Empty;
    public int IndexerPriority { get; init; } = 25;
    /// <summary>Audio languages the indexer reported for the release (language attribute), as <see cref="MediaLanguages"/> codes.</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];
    /// <summary>The indexer's <see cref="Indexer.DefaultLanguage"/>: assumed when the release name carries no language tag.</summary>
    public string? IndexerLanguage { get; init; }
}
