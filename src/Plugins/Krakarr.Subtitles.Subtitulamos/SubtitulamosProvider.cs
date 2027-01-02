using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Krakarr.Media.Parsing;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.Subtitulamos;

/// <summary>
/// Subtitulamos.tv: episodes only, no account or API key needed. Mostly Spanish and English subtitles.
/// Searches for the show via <c>/search/query?q=...</c>, navigates to the season/episode page, and parses subtitle versions.
/// </summary>
public sealed partial class SubtitulamosProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration) : ISubtitleProvider
{
    public const string ProviderName = "subtitulamos";
    public const string HttpClientName = "subtitulamos";
    private const long MaxJsonBytes = 1024 * 1024;
    private const long MaxHtmlBytes = 2 * 1024 * 1024;

    public string Name => ProviderName;
    public string DisplayName => "Subtitulamos.tv";
    public SubtitleProviderDescriptor Descriptor => new(
        "Episodes only via Subtitulamos.tv. No account or API key needed.",
        SubtitleProviderMedia.EpisodesOnly,
        DefaultEnabled: false,
        LanguagesNote: "Mostly Spanish & English");

    private string BaseUrl => (configuration["Subtitulamos:BaseUrl"] ?? "https://www.subtitulamos.tv").TrimEnd('/');

    public bool IsConfigured(SubtitleSettings settings) => settings.GetProvider(ProviderName).Enabled;

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default)
    {
        if (query.MediaType != MediaType.Series || query.SeasonNumber is not { } season || query.EpisodeNumber is not { } episode)
            return [];

        var show = await FindShowAsync(query.Title, ct);
        if (show is null) return [];

        var html = await GetTextAsync($"{BaseUrl}/shows/{show.Value.Id}/season/{season}", ct);
        if (html is null) return [];

        if (!IsOnSeason(html, season))
        {
            var seasonPath = FindChoicePath(html, "season-choices", season);
            if (seasonPath is null) return [];
            html = await GetTextAsync(BaseUrl + seasonPath, ct);
            if (html is null) return [];
        }

        if (!IsOnEpisode(html, season, episode))
        {
            var episodePath = FindChoicePath(html, "episode-choices", episode);
            if (episodePath is null) return [];
            html = await GetTextAsync(BaseUrl + episodePath, ct);
            if (html is null) return [];
        }

        return ParseEpisodePage(html, query, show.Value.Name, season, episode);
    }

    private async Task<(int Id, string Name)?> FindShowAsync(string title, CancellationToken ct)
    {
        using var request = SubtitleHttp.Get($"{BaseUrl}/search/query?q={Uri.EscapeDataString(title)}", json: true);
        using var response = await SubtitleHttp.SendAsync(Client, request, DisplayName, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        SubtitleHttp.EnsureSuccess(response, DisplayName);

        await using var stream = await response.Content.ReadAsBoundedStreamAsync(MaxJsonBytes, ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var shows = ParseShows(doc);
        if (shows.Count == 0) return null;

        var normalized = ReleaseParser.NormalizeTitle(title);
        return shows.FirstOrDefault(s => ReleaseParser.NormalizeTitle(s.Name) == normalized, shows[0]);
    }

    internal static List<(int Id, string Name)> ParseShows(JsonDocument doc)
    {
        var shows = new List<(int, string)>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return shows;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("show_id", out var idEl) && idEl.TryGetInt32(out var id)
                && item.TryGetProperty("show_name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(nameEl.GetString()))
            {
                shows.Add((id, nameEl.GetString()!));
            }
        }

        return shows;
    }

    internal static bool IsOnSeason(string html, int season) =>
        EpisodeNumbersPattern().Match(html) is { Success: true } m
        && int.TryParse(m.Groups["season"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var s)
        && s == season;

    internal static bool IsOnEpisode(string html, int season, int episode) =>
        EpisodeNumbersPattern().Match(html) is { Success: true } m
        && int.TryParse(m.Groups["season"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var s)
        && int.TryParse(m.Groups["episode"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var e)
        && s == season && e == episode;

    internal static string? FindChoicePath(string html, string containerId, int number)
    {
        var blockMatch = Regex.Match(
            html,
            $@"id=""{Regex.Escape(containerId)}""[^>]*>(?<inner>.*?)</div>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(2));
        if (!blockMatch.Success) return null;

        var target = number.ToString(CultureInfo.InvariantCulture);
        foreach (Match m in ChoiceLinkPattern().Matches(blockMatch.Groups["inner"].Value))
        {
            if (m.Groups["label"].Value.Trim() == target)
            {
                var href = m.Groups["href"].Value.Trim();
                return href.StartsWith('/') ? href : null;
            }
        }

        return null;
    }

    /// <summary>The episode a page is about.</summary>
    private sealed record PageEpisode(string ShowName, int Season, int Episode)
    {
        public string Tag { get; } = $"S{Season:00}E{Episode:00}";
    }

    internal static List<SubtitleCandidate> ParseEpisodePage(string html, SubtitleQuery query, string showName, int season, int episode)
    {
        var wanted = query.Languages.Select(l => l.ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = new List<SubtitleCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var page = new PageEpisode(showName, season, episode);

        var langMatches = LanguageHeaderPattern().Matches(html);
        for (var i = 0; i < langMatches.Count; i++)
        {
            var rawLang = WebUtility.HtmlDecode(langMatches[i].Groups[1].Value).Trim();
            var language = ToKrakarrLanguage(rawLang);
            if (language is null || (wanted.Count > 0 && !wanted.Contains(language))) continue;

            var start = langMatches[i].Index;
            var end = i + 1 < langMatches.Count ? langMatches[i + 1].Index : html.Length;
            ParseLanguageSection(html[start..end], language, page, seen, results);
        }

        return results;
    }

    private static void ParseLanguageSection(
        string section,
        string language,
        PageEpisode page,
        HashSet<string> seen,
        List<SubtitleCandidate> results)
    {
        foreach (Match version in VersionContainerPattern().Matches(section))
        {
            if (TryParseVersion(version.Value, language, page, seen) is { } candidate)
                results.Add(candidate);
        }
    }

    private static SubtitleCandidate? TryParseVersion(
        string vHtml,
        string language,
        PageEpisode page,
        HashSet<string> seen)
    {
        var dlMatch = DownloadLinkPattern().Match(vHtml);
        if (!dlMatch.Success) return null;

        var id = dlMatch.Groups[1].Value;
        if (!seen.Add(id)) return null;

        var versionName = VersionNamePattern().Match(vHtml) is { Success: true } vm
            ? WebUtility.HtmlDecode(vm.Groups[1].Value).Trim()
            : null;

        var releases = BuildReleases(page.ShowName, page.Tag, versionName);
        return new SubtitleCandidate
        {
            Provider = ProviderName,
            Payload = id,
            Language = language,
            ReleaseNames = releases,
            FileName = releases.FirstOrDefault() is { } first ? first + ".srt" : $"{page.ShowName}.{page.Tag}.srt",
            SeasonNumber = page.Season,
            EpisodeNumber = page.Episode,
            FeatureTitle = page.ShowName,
        };
    }

    private static List<string> BuildReleases(string showName, string episodeTag, string? versionName)
    {
        if (string.IsNullOrWhiteSpace(versionName)) return [];
        var list = new List<string>();
        foreach (var part in versionName.Split(['/', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            list.Add($"{showName}.{episodeTag}.{part}".Replace(' ', '.'));
        if (list.Count > 1)
            list.Add($"{showName}.{episodeTag}.{versionName}".Replace(' ', '.'));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string? ToKrakarrLanguage(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "español (españa)" or "español (latinoamérica)" or "español" => "es",
        "català" => "ca",
        "galego" => "gl",
        "français" => "fr",
        "english" => "en",
        var value => Languages.Normalize(value),
    };

    public async Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default)
    {
        if (!int.TryParse(candidate.Payload, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new SubtitleProviderException("Subtitulamos.tv returned an unexpected subtitle id");

        return await SubtitleHttp.DownloadAsync(Client, $"{BaseUrl}/subtitles/{candidate.Payload}/download", candidate, DisplayName, ct);
    }

    public async Task<string> TestAsync(SubtitleSettings settings, CancellationToken ct = default)
    {
        var show = await FindShowAsync("Westworld", ct);
        return show is not null ? "Subtitulamos.tv is reachable" : "Subtitulamos.tv is reachable, but found nothing for a test search";
    }

    private async Task<string?> GetTextAsync(string url, CancellationToken ct)
    {
        using var request = SubtitleHttp.Get(url);
        using var response = await SubtitleHttp.SendAsync(Client, request, DisplayName, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        SubtitleHttp.EnsureSuccess(response, DisplayName);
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

    [GeneratedRegex(@"id=""episode-numbers""[^>]*>\s*\((?<season>\d+)x(?<episode>\d+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpisodeNumbersPattern();

    [GeneratedRegex(@"<a\s+[^>]*href=""(?<href>/episodes/[^""]+)""[^>]*>(?<label>\d+)</a>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChoiceLinkPattern();

    [GeneratedRegex(@"<div\s+class=""[^""]*language-name[^""]*""[^>]*>([^<]+)</div>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LanguageHeaderPattern();

    [GeneratedRegex(@"<div\s+class=""version-container\b[^>]*>.*?</div>\s*</div>\s*</div>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionContainerPattern();

    [GeneratedRegex(@"<p\s+class=""text tiny spaced bold""[^>]*>([^<]+)</p>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionNamePattern();

    [GeneratedRegex(@"href=""/subtitles/(\d+)/download""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DownloadLinkPattern();
}
