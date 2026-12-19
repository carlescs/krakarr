using System.Globalization;
using System.Net;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Krakarr.Media.Parsing;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles;

/// <summary>
/// Gestdown, a JSON API in front of Addic7ed's TV subtitles. No account needed; episodes only. Finds the show by its
/// TheTVDB id (else by name), then lists the episode's subtitles one language at a time.
/// </summary>
public sealed class GestdownProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration) : ISubtitleProvider
{
    public const string ProviderName = "gestdown";
    public const string HttpClientName = "gestdown";
    private const string UserAgent = "Krakarr v0.1.0";
    private const long MaxJsonBytes = 1024 * 1024;

    public string Name => ProviderName;
    public string DisplayName => "Addic7ed (Gestdown)";

    private string BaseUrl => (configuration["Gestdown:BaseUrl"] ?? "https://api.gestdown.info").TrimEnd('/');

    public bool IsConfigured(SubtitleSettings settings) => settings.Gestdown.Enabled;

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default)
    {
        if (query.MediaType != MediaType.Series || query.SeasonNumber is not { } season || query.EpisodeNumber is not { } episode) return [];

        var show = await FindShowAsync(query, ct);
        if (show is null) return [];

        var results = new List<SubtitleCandidate>();
        foreach (var language in query.Languages.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var url = $"{BaseUrl}/subtitles/get/{Uri.EscapeDataString(show.Value.Id)}/{season}/{episode}/{Uri.EscapeDataString(ToGestdownLanguage(language))}";
            using var request = NewRequest(url);
            using var response = await SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) continue;
            // 423: Gestdown is fetching the show from Addic7ed; it has nothing yet, so a later search should try again.
            if (response.StatusCode == HttpStatusCode.Locked)
                throw new SubtitleProviderException("Gestdown is still fetching this show from Addic7ed; try again later");
            EnsureSuccess(response);

            await using var stream = await response.Content.ReadAsBoundedStreamAsync(MaxJsonBytes, ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            results.AddRange(ParseSubtitles(doc, language, show.Value.Name, season, episode, show.Value.ById));
        }

        return results;
    }

    /// <summary>The show by TheTVDB id, else the search result named exactly like the series (else the first one).</summary>
    private async Task<(string Id, string Name, bool ById)?> FindShowAsync(SubtitleQuery query, CancellationToken ct)
    {
        if (query.TvdbId is { } tvdb)
        {
            var byId = await GetShowsAsync($"{BaseUrl}/shows/external/tvdb/{tvdb.ToString(CultureInfo.InvariantCulture)}", ct);
            if (byId.Count > 0) return (byId[0].Id, byId[0].Name, true);
        }

        var byName = await GetShowsAsync($"{BaseUrl}/shows/search/{Uri.EscapeDataString(query.Title)}", ct);
        if (byName.Count == 0) return null;
        var normalized = ReleaseParser.NormalizeTitle(query.Title);
        var show = byName.FirstOrDefault(s => ReleaseParser.NormalizeTitle(s.Name) == normalized, byName[0]);
        return (show.Id, show.Name, false);
    }

    private async Task<List<(string Id, string Name)>> GetShowsAsync(string url, CancellationToken ct)
    {
        using var request = NewRequest(url);
        using var response = await SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) return [];
        EnsureSuccess(response);
        await using var stream = await response.Content.ReadAsBoundedStreamAsync(MaxJsonBytes, ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseShows(doc);
    }

    internal static List<(string Id, string Name)> ParseShows(JsonDocument doc)
    {
        var shows = new List<(string, string)>();
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("shows", out var arr) || arr.ValueKind != JsonValueKind.Array) return shows;
        foreach (var show in arr.EnumerateArray())
        {
            if (Str(show, "id") is { } id && Str(show, "name") is { } name) shows.Add((id, name));
        }

        return shows;
    }

    /// <summary>Krakarr language code → the Addic7ed language name Gestdown expects.</summary>
    internal static string ToGestdownLanguage(string code) => code.ToLowerInvariant() switch
    {
        "pt-br" => "Portuguese (Brazilian)",
        "zh-cn" => "Chinese (Simplified)",
        "zh-tw" => "Chinese (Traditional)",
        "fa" => "Persian",
        var c => Languages.Name(c),
    };

    /// <param name="byId">The show was found by its TheTVDB id, so it is the right one whatever Addic7ed calls it.</param>
    internal static List<SubtitleCandidate> ParseSubtitles(JsonDocument doc, string language, string showName, int season, int episode, bool byId)
    {
        var results = new List<SubtitleCandidate>();
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("matchingSubtitles", out var subs) || subs.ValueKind != JsonValueKind.Array) return results;

        var episodeTag = $"S{season:00}E{episode:00}";
        foreach (var item in subs.EnumerateArray())
        {
            var uri = Str(item, "downloadUri");
            // Subtitles still being translated on Addic7ed are partial.
            if (uri is null || !Bool(item, "completed")) continue;

            var version = Str(item, "version");
            // Addic7ed names the release by its group or source ("DIMENSION", "720p.WEB-NTb"); give the parser a full name.
            var release = version is null ? null : $"{showName}.{episodeTag}.{version}".Replace(' ', '.');
            results.Add(new SubtitleCandidate
            {
                Provider = ProviderName,
                Payload = uri,
                Language = language,
                // "release", when Gestdown knows it, is the full scene name.
                ReleaseNames = new[] { Str(item, "release"), release }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                FileName = release is null ? null : release + ".srt",
                HearingImpaired = Bool(item, "hearingImpaired"),
                TrustedUploader = Bool(item, "corrected"),
                Downloads = item.TryGetProperty("downloadCount", out var dc) && dc.TryGetInt32(out var n) ? n : 0,
                SeasonNumber = season,
                EpisodeNumber = episode,
                FeatureTitle = showName,
                MatchedById = byId,
            });
        }

        return results;
    }

    public async Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default)
    {
        // The download path comes from Gestdown's own answer; never follow it to another host.
        if (!candidate.Payload.StartsWith('/'))
            throw new SubtitleProviderException("Gestdown returned an unexpected download link");

        using var request = NewRequest(BaseUrl + candidate.Payload);
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new SubtitleProviderException($"Gestdown subtitle download failed with HTTP {(int)response.StatusCode}");

        byte[] bytes;
        try
        {
            bytes = await response.Content.ReadAsByteArrayAsync(BoundedContent.MaxSubtitleBytes, ct);
        }
        catch (ResponseTooLargeException ex)
        {
            throw new SubtitleProviderException($"Gestdown subtitle download failed: {ex.Message}");
        }

        return SubtitleArchive.Extract(bytes, candidate, "Gestdown");
    }

    public async Task<string> TestAsync(SubtitleSettings settings, CancellationToken ct = default)
    {
        var shows = await GetShowsAsync($"{BaseUrl}/shows/search/{Uri.EscapeDataString("Breaking Bad")}", ct);
        return shows.Count > 0 ? "Gestdown is reachable" : "Gestdown is reachable, but found nothing for a test search";
    }

    private static HttpRequestMessage NewRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/json");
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
            throw new SubtitleProviderException($"Cannot reach Gestdown: {ex.Message}");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw response.StatusCode == HttpStatusCode.TooManyRequests
            ? new SubtitleProviderException("Gestdown rate limit reached")
            : new SubtitleProviderException($"Gestdown request failed with HTTP {(int)response.StatusCode}");
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
