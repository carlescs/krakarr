using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.Subdivx;

/// <summary>
/// Subdivx via the SubX REST API (<c>https://subx-api.duckdns.org</c>).
/// Spanish subtitles only (<c>es</c>) for movies and episodes; requires a free SubX API key.
/// </summary>
public sealed class SubdivxProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration) : ISubtitleProvider
{
    public const string ProviderName = "subdivx";
    public const string HttpClientName = "subdivx";
    private const long MaxJsonBytes = 2 * 1024 * 1024;

    public string Name => ProviderName;
    public string DisplayName => "Subdivx (SubX)";
    public SubtitleProviderDescriptor Descriptor => new(
        "Movies and episodes in Spanish via the SubX API (subx-api.duckdns.org).",
        SubtitleProviderMedia.MoviesAndEpisodes,
        DefaultEnabled: false,
        Fields:
        [
            new("apiKey", "SubX API key", "password", "Create a free API key at https://subx-api.duckdns.org.", Required: true),
        ],
        LanguagesNote: "Spanish only");

    private string BaseUrl => (configuration["Subdivx:BaseUrl"] ?? "https://subx-api.duckdns.org").TrimEnd('/');

    private static SubtitleProviderSettings Config(SubtitleSettings settings) => settings.GetProvider(ProviderName);

    public bool IsConfigured(SubtitleSettings settings)
    {
        var cfg = Config(settings);
        return cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.ApiKey);
    }

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default)
    {
        if (!query.Languages.Any(l => string.Equals(l, "es", StringComparison.OrdinalIgnoreCase)))
            return [];

        var apiKey = Config(settings).ApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey)) return [];

        var url = $"{BaseUrl}/api/subtitles/search?{BuildSearchParameters(query)}";
        using var request = NewRequest(url, apiKey);
        using var response = await SubtitleHttp.SendAsync(Client, request, DisplayName, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SubtitleProviderException("SubX rejected the API key");
        SubtitleHttp.EnsureSuccess(response, DisplayName);

        await using var stream = await response.Content.ReadAsBoundedStreamAsync(MaxJsonBytes, ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseSearchResults(doc, query);
    }

    internal static string BuildSearchParameters(SubtitleQuery q)
    {
        var series = q.MediaType == MediaType.Series;
        var p = new List<(string Key, string Value)>
        {
            ("limit", "50"),
            ("video_type", series ? "episode" : "movie"),
            ("title", q.Title),
        };
        if (series)
        {
            if (q.SeasonNumber is { } s) p.Add(("season", s.ToString(CultureInfo.InvariantCulture)));
            if (q.EpisodeNumber is { } e) p.Add(("episode", e.ToString(CultureInfo.InvariantCulture)));
        }
        else if (q.Year > 0)
        {
            p.Add(("year", q.Year.ToString(CultureInfo.InvariantCulture)));
        }

        return string.Join('&', p.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    internal static List<SubtitleCandidate> ParseSearchResults(JsonDocument doc, SubtitleQuery query)
    {
        var results = new List<SubtitleCandidate>();
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
            return results;

        var series = query.MediaType == MediaType.Series;
        foreach (var item in items.EnumerateArray())
        {
            var id = Str(item, "id");
            if (id is null || !IsSafeId(id)) continue;

            var season = Int(item, "season");
            var episode = Int(item, "episode");
            if (series && (season != query.SeasonNumber || episode != query.EpisodeNumber)) continue;

            var title = Str(item, "title");
            var description = Str(item, "description");
            var releases = new[] { description, title }
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            results.Add(new SubtitleCandidate
            {
                Provider = ProviderName,
                Payload = id,
                Language = "es",
                ReleaseNames = releases,
                FileName = title is null ? $"{id}.srt" : $"{title}.srt",
                Downloads = Int(item, "downloads") ?? 0,
                SeasonNumber = season,
                EpisodeNumber = episode,
                FeatureTitle = title,
            });
        }

        return results;
    }

    public async Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default)
    {
        var apiKey = Config(settings).ApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new SubtitleProviderException("A SubX API key is required");
        if (!IsSafeId(candidate.Payload))
            throw new SubtitleProviderException("Subdivx returned an unexpected subtitle id");

        using var request = NewRequest($"{BaseUrl}/api/subtitles/{Uri.EscapeDataString(candidate.Payload)}/download", apiKey, json: false);
        using var response = await SubtitleHttp.SendAsync(Client, request, DisplayName, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SubtitleProviderException("SubX rejected the API key");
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
        if (!IsConfigured(settings))
            throw new SubtitleProviderException("A SubX API key is required");

        var apiKey = Config(settings).ApiKey!.Trim();
        using var request = NewRequest($"{BaseUrl}/api/subtitles/search?title=The%20Matrix&video_type=movie&limit=1", apiKey);
        using var response = await SubtitleHttp.SendAsync(Client, request, DisplayName, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SubtitleProviderException("SubX rejected the API key");
        SubtitleHttp.EnsureSuccess(response, DisplayName);

        return "Subdivx (SubX) API key OK";
    }

    private static bool IsSafeId(string id) =>
        !string.IsNullOrWhiteSpace(id)
        && !id.Contains('/')
        && !id.Contains('\\')
        && !id.Contains("..", StringComparison.Ordinal);

    private HttpClient Client => SubtitleHttp.CreateClient(httpClientFactory, HttpClientName);

    private static HttpRequestMessage NewRequest(string url, string apiKey, bool json = true)
    {
        var request = SubtitleHttp.Get(url, json);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n)
            ? n
            : null;
}
