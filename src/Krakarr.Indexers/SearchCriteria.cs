using Krakarr.Core.Domain;

namespace Krakarr.Indexers;

public enum SearchType
{
    Generic,
    Movie,
    Tv,
}

/// <summary>What to look for. Plugins read it, so add properties rather than changing those there are.</summary>
public sealed record SearchCriteria
{
    public SearchType Type { get; init; } = SearchType.Generic;
    public string? Query { get; init; }
    public string? ImdbId { get; init; }
    public int? TmdbId { get; init; }
    public int? TvdbId { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public int Limit { get; init; } = 100;
    /// <summary>When true, fetch the latest releases (RSS) instead of searching.</summary>
    public bool Rss { get; init; }
    /// <summary>
    /// Other names of the title, ready to use as text queries (movies include the year). An indexer that cannot search
    /// by id is also queried with a few of them, in its default language.
    /// </summary>
    public IReadOnlyList<AlternateTitleInfo> AlternateTitles { get; init; } = [];
    /// <summary>Categories searched on top of the indexer's movie or TV ones (the library's <c>SearchCategories</c>, e.g. 5070 TV/Anime).</summary>
    public IReadOnlyList<int> ExtraCategories { get; init; } = [];
    /// <summary>
    /// Absolute number of the wanted episode (anime): also searched as the text query "Title 05", since fansub releases
    /// name no season.
    /// </summary>
    public int? AbsoluteEpisode { get; init; }
    /// <summary>
    /// Air date of the wanted episode (daily shows): searched instead of <see cref="Season"/> and <see cref="Episode"/>, which
    /// get a query of their own.
    /// </summary>
    public DateOnly? AirDate { get; init; }
    /// <summary>
    /// Years the wanted season of a daily show aired in, latest first: the last few are also searched as the text query
    /// "Title 2024", since its releases name dates rather than seasons.
    /// </summary>
    public IReadOnlyList<int> AirYears { get; init; } = [];
}
