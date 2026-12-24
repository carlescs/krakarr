using System.Globalization;
using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Krakarr.Core.Configuration;

namespace Krakarr.Core.Metadata;

/// <summary>A review of a movie or show written by a TMDB user.</summary>
public sealed record TitleReview
{
    public required string Author { get; init; }
    /// <summary>The author's own score (1-10); null when they didn't give one.</summary>
    public double? Rating { get; init; }
    /// <summary>The review as plain text, with line breaks.</summary>
    public required string Content { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    /// <summary>The review's page on TMDB.</summary>
    public required string Url { get; init; }
}

/// <summary>Reads the reviews of a movie or show. TMDB only returns those written in the requested language.</summary>
public static partial class TmdbReviews
{
    private const string English = "en-US";

    /// <summary>
    /// The first page (20) of reviews in the metadata language, followed by the first page in English: most languages
    /// have few or no reviews. <paramref name="kind"/> is TMDB's path segment, "movie" or "tv".
    /// </summary>
    public static async Task<IReadOnlyList<TitleReview>> GetAsync(TmdbApi api, MetadataSettings meta, string kind, int tmdbId, CancellationToken ct = default)
    {
        var path = $"3/{kind}/{tmdbId.ToString(CultureInfo.InvariantCulture)}/reviews?page=1";
        var isEnglish = meta.Language.Split('-')[0].Equals("en", StringComparison.OrdinalIgnoreCase);
        MetadataSettings[] languages = isEnglish ? [meta] : [meta, meta with { Language = English }];
        var pages = await Task.WhenAll(languages.Select(m => api.GetAsync<TmdbPaged<TmdbReview>>(m, path, ct)));
        return pages.SelectMany(p => p.Results)
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .DistinctBy(r => r.Id)
            .Select(Map)
            .Where(r => r.Content.Length > 0)
            .ToList();
    }

    private static TitleReview Map(TmdbReview r) => new()
    {
        Author = string.IsNullOrWhiteSpace(r.Author) ? "Anonymous" : r.Author.Trim(),
        Rating = r.AuthorDetails?.Rating is > 0 and var rating ? rating : null,
        Content = PlainText(r.Content),
        CreatedAt = DateTimeOffset.TryParse(r.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created) ? created : null,
        Url = $"https://www.themoviedb.org/review/{Uri.EscapeDataString(r.Id!)}",
    };

    /// <summary>Reviews mix Markdown emphasis with a little HTML; both are dropped, leaving the text and its line breaks.</summary>
    internal static string PlainText(string? content)
    {
        var text = (content ?? "").ReplaceLineEndings("\n");
        text = HtmlTag().Replace(text, "");
        text = WebUtility.HtmlDecode(text).Replace("**", "", StringComparison.Ordinal).Replace("__", "", StringComparison.Ordinal);
        return BlankLines().Replace(text, "\n\n").Trim();
    }

    [GeneratedRegex(@"</?(?:a|b|i|u|s|p|br|em|strong|span|div|blockquote|spoiler)(?:\s[^<>]*)?/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\n(?:[^\S\n]*\n){2,}")]
    private static partial Regex BlankLines();

    private sealed record TmdbReview
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
        [JsonPropertyName("author")] public string? Author { get; init; }
        [JsonPropertyName("author_details")] public TmdbReviewAuthor? AuthorDetails { get; init; }
        [JsonPropertyName("content")] public string? Content { get; init; }
        [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }
    }

    private sealed record TmdbReviewAuthor([property: JsonPropertyName("rating")] double? Rating);
}
