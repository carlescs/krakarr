using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.YifySubtitles;

/// <summary>
/// YIFY Subtitles (yifysubtitles.ch). Movies only, no account or API key needed.
/// Looks up the movie page by IMDb id (<c>/movie-imdb/{imdbId}</c>) and downloads zip archives.
/// </summary>
public sealed partial class YifySubtitlesProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration) : ISubtitleProvider
{
    public const string ProviderName = "yifysubtitles";
    public const string HttpClientName = "yifysubtitles";
    private const long MaxHtmlBytes = 2 * 1024 * 1024;
    private const string BrowserUserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public string Name => ProviderName;
    public string DisplayName => "YIFY Subtitles";
    public SubtitleProviderDescriptor Descriptor => new(
        "Movies only via YIFY Subtitles. No account or API key needed.",
        SubtitleProviderMedia.MoviesOnly,
        DefaultEnabled: false);

    private string BaseUrl => (configuration["YifySubtitles:BaseUrl"] ?? "https://yifysubtitles.ch").TrimEnd('/');

    public bool IsConfigured(SubtitleSettings settings) => settings.GetProvider(ProviderName).Enabled;

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default)
    {
        if (query.MediaType != MediaType.Movie) return [];
        var imdb = NormalizeImdbId(query.ImdbId);
        if (imdb is null) return [];

        using var request = NewRequest($"{BaseUrl}/movie-imdb/{imdb}");
        using var response = await SubtitleHttp.SendAsync(Client, request, DisplayName, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        SubtitleHttp.EnsureSuccess(response, DisplayName);

        var html = await ReadBoundedTextAsync(response, ct);
        return ParseMoviePage(html, query);
    }

    internal static List<SubtitleCandidate> ParseMoviePage(string html, SubtitleQuery query)
    {
        var wanted = query.Languages.Select(l => l.ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = new List<SubtitleCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match row in RowPattern().Matches(html))
        {
            if (TryParseRow(row.Groups["body"].Value, wanted, query, seen) is { } candidate)
                results.Add(candidate);
        }

        return results;
    }

    private static SubtitleCandidate? TryParseRow(string body, HashSet<string> wanted, SubtitleQuery query, HashSet<string> seen)
    {
        var langMatch = LangPattern().Match(body);
        if (!langMatch.Success) return null;

        var language = ToKrakarrLanguage(WebUtility.HtmlDecode(langMatch.Groups[1].Value).Trim());
        if (language is null || (wanted.Count > 0 && !wanted.Contains(language))) return null;

        var linkMatch = LinkPattern().Match(body);
        if (!linkMatch.Success) return null;

        var slug = ExtractSlug(linkMatch.Groups["href"].Value.Trim());
        if (slug is null || !seen.Add(slug)) return null;

        var releases = ParseReleases(linkMatch.Groups["text"].Value);
        return new SubtitleCandidate
        {
            Provider = ProviderName,
            Payload = slug,
            Language = language,
            ReleaseNames = releases,
            FileName = releases.FirstOrDefault() is { } first ? first + ".srt" : slug + ".srt",
            HearingImpaired = IsHearingImpaired(body),
            Downloads = ParseRating(body),
            FeatureTitle = query.Title,
            FeatureYear = query.Year > 0 ? query.Year : null,
            MatchedById = true,
        };
    }

    private static int ParseRating(string body) =>
        RatingPattern().Match(body) is { Success: true } rm
        && int.TryParse(rm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r)
            ? Math.Max(0, r)
            : 0;

    private static bool IsHearingImpaired(string body)
    {
        if (OtherCellPattern().Match(body) is not { Success: true } om) return false;
        var other = om.Groups[1].Value;
        return other.Contains("hi", StringComparison.OrdinalIgnoreCase)
            || other.Contains("hearing", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default)
    {
        if (!IsSafeSlug(candidate.Payload))
            throw new SubtitleProviderException("YIFY Subtitles returned an unexpected download link");

        using var request = NewRequest($"{BaseUrl}/subtitle/{Uri.EscapeDataString(candidate.Payload)}.zip");
        request.Headers.Referrer = new Uri($"{BaseUrl}/subtitles/{Uri.EscapeDataString(candidate.Payload)}");
        using var response = await SubtitleHttp.SendAsync(Client, request, DisplayName, ct);
        if (!response.IsSuccessStatusCode)
            throw new SubtitleProviderException($"{DisplayName} subtitle download failed with HTTP {(int)response.StatusCode}");

        byte[] bytes;
        try
        {
            bytes = await response.Content.ReadAsByteArrayAsync(BoundedContent.MaxSubtitleBytes, ct);
        }
        catch (ResponseTooLargeException ex)
        {
            throw new SubtitleProviderException($"{DisplayName} subtitle download failed: {ex.Message}");
        }

        return SubtitleArchive.Extract(bytes, candidate, DisplayName);
    }

    public async Task<string> TestAsync(SubtitleSettings settings, CancellationToken ct = default)
    {
        var candidates = await SearchAsync(
            new SubtitleQuery { MediaType = MediaType.Movie, Title = "The Matrix", Year = 1999, ImdbId = "tt0133093", Languages = ["en"] },
            settings,
            ct);
        return candidates.Count > 0 ? "YIFY Subtitles is reachable" : "YIFY Subtitles is reachable, but found nothing for a test search";
    }

    internal static string? ToKrakarrLanguage(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "brazilian portuguese" or "portuguese (brazil)" => "pt-br",
        "farsi/persian" or "persian" => "fa",
        "chinese bg code" or "chinese (traditional)" or "big 5 code" => "zh-tw",
        "chinese" or "chinese (simplified)" => "zh-cn",
        "spanish (latin america)" => "es",
        var value => Languages.Normalize(value),
    };

    private static string? NormalizeImdbId(string? imdbId)
    {
        if (string.IsNullOrWhiteSpace(imdbId)) return null;
        var trimmed = imdbId.Trim();
        if (trimmed.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(trimmed[2..], NumberStyles.None, CultureInfo.InvariantCulture, out _) ? "tt" + trimmed[2..] : null;
        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? "tt" + trimmed : null;
    }

    private static string? ExtractSlug(string href)
    {
        const string prefix = "/subtitles/";
        if (!href.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var slug = href[prefix.Length..].Trim('/');
        return IsSafeSlug(slug) ? slug : null;
    }

    private static bool IsSafeSlug(string slug) =>
        !string.IsNullOrWhiteSpace(slug)
        && !slug.Contains('/')
        && !slug.Contains('\\')
        && !slug.Contains("..", StringComparison.Ordinal);

    private static List<string> ParseReleases(string innerHtml)
    {
        var withoutMuted = MutedLabelPattern().Replace(innerHtml, string.Empty);
        var withNewlines = BreakPattern().Replace(withoutMuted, "\n");
        var plain = HtmlTagPattern().Replace(withNewlines, string.Empty);
        return WebUtility.HtmlDecode(plain)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<string> ReadBoundedTextAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(MaxHtmlBytes, ct);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (ResponseTooLargeException ex)
        {
            throw new SubtitleProviderException($"{DisplayName} returned an oversized response: {ex.Message}");
        }
    }

    private HttpClient Client => SubtitleHttp.CreateClient(httpClientFactory, HttpClientName);

    private static HttpRequestMessage NewRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        return request;
    }

    [GeneratedRegex(@"<tr\b[^>]*\bdata-id=""[^""]+""[^>]*>(?<body>.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RowPattern();

    [GeneratedRegex(@"<span\s+class=""sub-lang""[^>]*>(.*?)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LangPattern();

    [GeneratedRegex(@"<a\s+[^>]*href=""(?<href>/subtitles/[^""]+)""[^>]*>(?<text>.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"<td\s+class=""rating-cell""[^>]*>.*?<span[^>]*>(-?\d+)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RatingPattern();

    [GeneratedRegex(@"<td\s+class=""other-cell""[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherCellPattern();

    [GeneratedRegex(@"<span\s+class=""text-muted""[^>]*>.*?</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MutedLabelPattern();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BreakPattern();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagPattern();
}
