using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles;

/// <summary>
/// Podnapisi.net, through its XML search (the one subliminal and Bazarr use). No account needed. Searches by title
/// (plus year for movies, season and episode for series), one language at a time, and downloads zip archives.
/// </summary>
public sealed class PodnapisiProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration) : ISubtitleProvider
{
    public const string ProviderName = "podnapisi";
    public const string HttpClientName = "podnapisi";
    private const string UserAgent = "Krakarr v0.1.0";
    /// <summary>Pages read per language; Podnapisi lists about ten results a page, best matches first.</summary>
    private const int MaxPages = 3;
    private const long MaxSearchBytes = 2 * 1024 * 1024;

    public string Name => ProviderName;
    public string DisplayName => "Podnapisi";

    private string BaseUrl => (configuration["Podnapisi:BaseUrl"] ?? "https://www.podnapisi.net").TrimEnd('/');

    public bool IsConfigured(SubtitleSettings settings) => settings.Podnapisi.Enabled;

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default)
    {
        var results = new List<SubtitleCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var language in query.Languages.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var (candidates, pages) = await SearchPageAsync(query, language, page, ct);
                results.AddRange(candidates.Where(c => seen.Add(c.Payload)));
                if (page >= pages) break;
            }
        }

        return results;
    }

    private async Task<(List<SubtitleCandidate> Candidates, int Pages)> SearchPageAsync(SubtitleQuery query, string language, int page, CancellationToken ct)
    {
        using var request = NewRequest($"{BaseUrl}/subtitles/search/old?{BuildSearchParameters(query, language, page)}");
        using var response = await SendAsync(request, ct);
        EnsureSuccess(response);
        await using var stream = await response.Content.ReadAsBoundedStreamAsync(MaxSearchBytes, ct);
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            doc = await XDocument.LoadAsync(reader, LoadOptions.None, ct);
        }
        catch (XmlException ex)
        {
            throw new SubtitleProviderException($"Podnapisi returned an unreadable answer: {ex.Message}");
        }

        return ParseSearchResults(doc, query);
    }

    internal static string BuildSearchParameters(SubtitleQuery q, string language, int page = 1)
    {
        var p = new List<(string Key, string Value)>
        {
            ("sXML", "1"),
            ("sL", ToPodnapisiLanguage(language)),
            ("sK", q.Title),
        };
        if (q.MediaType == MediaType.Series)
        {
            if (q.SeasonNumber is { } s) p.Add(("sTS", s.ToString(CultureInfo.InvariantCulture)));
            if (q.EpisodeNumber is { } e) p.Add(("sTE", e.ToString(CultureInfo.InvariantCulture)));
        }
        else if (q.Year > 0)
        {
            p.Add(("sY", q.Year.ToString(CultureInfo.InvariantCulture)));
        }

        if (page > 1) p.Add(("page", page.ToString(CultureInfo.InvariantCulture)));
        return string.Join('&', p.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    /// <summary>Krakarr language code → Podnapisi's (IETF style) code.</summary>
    internal static string ToPodnapisiLanguage(string code) => code.ToLowerInvariant() switch
    {
        "pt-br" => "pt-BR",
        "zh-cn" => "zh",
        "zh-tw" => "zh-TW",
        var c => c,
    };

    internal static (List<SubtitleCandidate> Candidates, int Pages) ParseSearchResults(XDocument doc, SubtitleQuery query)
    {
        var results = new List<SubtitleCandidate>();
        var root = doc.Root;
        if (root is null) return (results, 0);

        var pages = PositiveInt(root.Element("pagination")?.Element("count")?.Value) ?? 1;
        var series = query.MediaType == MediaType.Series;
        foreach (var item in root.Elements("subtitle"))
        {
            var pid = Text(item, "pid");
            var language = Languages.Normalize(Text(item, "language"));
            if (pid is null || language is null) continue;

            var season = PositiveInt(Text(item, "tvSeason"));
            var episode = PositiveInt(Text(item, "tvEpisode"));
            // A movie search can turn up episodes of a series with the same name, and the other way round.
            if (series != (season is not null || episode is not null)) continue;

            var flags = Text(item, "flags") ?? string.Empty;
            var releases = (Text(item, "release") ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            results.Add(new SubtitleCandidate
            {
                Provider = ProviderName,
                Payload = pid,
                Language = language,
                ReleaseNames = releases,
                FileName = releases.FirstOrDefault(),
                HearingImpaired = flags.Contains('n'),
                Forced = flags.Contains('f'),
                Downloads = PositiveInt(Text(item, "downloads")) ?? 0,
                SeasonNumber = season,
                EpisodeNumber = episode,
                FeatureTitle = Text(item, "title"),
                FeatureYear = PositiveInt(Text(item, "year")),
            });
        }

        return (results, pages);
    }

    public async Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default)
    {
        using var request = NewRequest($"{BaseUrl}/subtitles/{Uri.EscapeDataString(candidate.Payload)}/download");
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new SubtitleProviderException($"Podnapisi subtitle download failed with HTTP {(int)response.StatusCode}");

        byte[] bytes;
        try
        {
            bytes = await response.Content.ReadAsByteArrayAsync(BoundedContent.MaxSubtitleBytes, ct);
        }
        catch (ResponseTooLargeException ex)
        {
            throw new SubtitleProviderException($"Podnapisi subtitle download failed: {ex.Message}");
        }

        return SubtitleArchive.Extract(bytes, candidate, DisplayName);
    }

    public async Task<string> TestAsync(SubtitleSettings settings, CancellationToken ct = default)
    {
        var (candidates, _) = await SearchPageAsync(
            new SubtitleQuery { MediaType = MediaType.Movie, Title = "The Matrix", Year = 1999, Languages = ["en"] }, "en", 1, ct);
        return candidates.Count > 0 ? "Podnapisi is reachable" : "Podnapisi is reachable, but found nothing for a test search";
    }

    private static HttpRequestMessage NewRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new SubtitleProviderException($"Cannot reach Podnapisi: {ex.Message}");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw response.StatusCode == HttpStatusCode.TooManyRequests
            ? new SubtitleProviderException("Podnapisi rate limit reached")
            : new SubtitleProviderException($"Podnapisi request failed with HTTP {(int)response.StatusCode}");
    }

    private static string? Text(XElement e, string name)
    {
        var value = e.Element(name)?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static int? PositiveInt(string? s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
}
