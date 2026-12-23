namespace Krakarr.Core.Querying;

// Query-string parameters shared by the list endpoints, bound with [AsParameters].

/// <summary>The page a list request asks for, before clamping (see <see cref="PageRequest"/>).</summary>
public sealed record PageQuery(int? Page, int? PageSize)
{
    public PageRequest Clamp(int defaultSize, int maxSize) => PageRequest.From(Page, PageSize, defaultSize, maxSize);
}

/// <summary>The order a list request asks for: a sort key (see <see cref="SortMap{T}"/>) and its direction.</summary>
public sealed record SortQuery(string? Sort, bool? Desc);

/// <summary>What narrows the movie and series lists: search text, a named filter, a minimum IMDb rating and the library.</summary>
public sealed record LibraryListFilter(string? Q, string? Filter, double? MinRating, int? Library);
