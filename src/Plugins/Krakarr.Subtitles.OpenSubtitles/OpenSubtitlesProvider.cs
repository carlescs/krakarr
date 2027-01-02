using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.OpenSubtitles;

/// <summary>OpenSubtitles.com REST API (v1). Needs a consumer API key; an account raises the daily download quota.</summary>
public sealed class OpenSubtitlesProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration, TimeProvider time) : ISubtitleProvider, IDisposable
{
    public const string ProviderName = "opensubtitles";
    public const string HttpClientName = "opensubtitles";

    /// <summary>Search results carry no subtitles, only their descriptions: well under this.</summary>
    private const long MaxResponseBytes = 8 * 1024 * 1024;
    private const string UserAgent = "Krakarr v0.1.0";

    private readonly OpenSubtitlesBackoff _backoff = new(time);
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    /// <summary>Shared by every call, and only replaced while holding <see cref="_loginLock"/>.</summary>
    private (string User, string Token, string BaseUrl, DateTimeOffset Expires)? _session;

    public string Name => ProviderName;
    public string DisplayName => "OpenSubtitles";
    public SubtitleProviderDescriptor Descriptor => new(
        "Movies and episodes via OpenSubtitles.com API.",
        SubtitleProviderMedia.MoviesAndEpisodes,
        DefaultEnabled: true,
        Fields:
        [
            new("apiKey", "API key", "password", "Create a consumer at opensubtitles.com → API consumers.", Required: true),
            new("username", "Username (optional)", "text"),
            new("password", "Password", "password"),
        ],
        FooterHint: "Without an account, downloads are limited to a few per day; a free account raises the quota.");

    /// <summary>Automatic searches pause while either requests or downloads are blocked: a search we cannot act on still uses up the request quota.</summary>
    public DateTimeOffset? BackoffUntil => _backoff.DownloadsBlockedUntil;

    private string DefaultBaseUrl => (configuration["OpenSubtitles:BaseUrl"] ?? "https://api.opensubtitles.com/api/v1/").TrimEnd('/') + "/";

    private static SubtitleProviderSettings Config(SubtitleSettings settings) => settings.GetProvider(ProviderName, defaultEnabled: true);

    public bool IsConfigured(SubtitleSettings settings)
    {
        var cfg = Config(settings);
        return cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.ApiKey);
    }

    private void EnsureConfigured(SubtitleSettings settings)
    {
        if (!IsConfigured(settings)) throw new SubtitleProviderException("An OpenSubtitles API key is required");
    }

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default)
    {
        var parameters = BuildSearchParameters(query);
        using var request = NewRequest(HttpMethod.Get, DefaultBaseUrl + "subtitles?" + parameters, settings);
        using var response = await SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsBoundedStreamAsync(MaxResponseBytes, ct), cancellationToken: ct);
        return ParseSearchResults(doc, query);
    }

    /// <summary>Query string with keys sorted alphabetically and lower-case values, as the API requires (it redirects otherwise).</summary>
    internal static string BuildSearchParameters(SubtitleQuery q)
    {
        var p = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["languages"] = string.Join(',', q.Languages.Select(l => l.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal)),
        };

        var imdb = ImdbNumber(q.ImdbId);
        if (q.MediaType == MediaType.Series) AddEpisodeParameters(p, q, imdb);
        else AddMovieParameters(p, q, imdb);

        if (!string.IsNullOrEmpty(q.FileHash)) p["moviehash"] = q.FileHash.ToLowerInvariant();

        return string.Join('&', p.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    private static void AddEpisodeParameters(SortedDictionary<string, string> p, SubtitleQuery q, string? imdb)
    {
        p["type"] = "episode";
        if (imdb is not null) p["parent_imdb_id"] = imdb;
        else p["query"] = q.Title.ToLowerInvariant();
        if (q.SeasonNumber is { } s) p["season_number"] = s.ToString(CultureInfo.InvariantCulture);
        if (q.EpisodeNumber is { } e) p["episode_number"] = e.ToString(CultureInfo.InvariantCulture);
    }

    private static void AddMovieParameters(SortedDictionary<string, string> p, SubtitleQuery q, string? imdb)
    {
        p["type"] = "movie";
        if (imdb is not null) p["imdb_id"] = imdb;
        else if (q.TmdbId is { } tmdb) p["tmdb_id"] = tmdb.ToString(CultureInfo.InvariantCulture);
        else
        {
            p["query"] = q.Title.ToLowerInvariant();
            if (q.Year > 0) p["year"] = q.Year.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>IMDb numeric id without "tt" and leading zeros ("tt0133093" → "133093").</summary>
    internal static string? ImdbNumber(string? imdb)
    {
        if (string.IsNullOrWhiteSpace(imdb)) return null;
        var digits = imdb.Trim().TrimStart('t', 'T').TrimStart('0');
        return digits.Length > 0 && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    internal static List<SubtitleCandidate> ParseSearchResults(JsonDocument doc, SubtitleQuery query)
    {
        var results = new List<SubtitleCandidate>();
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return results;
        var byId = ImdbNumber(query.ImdbId) is not null || (query.MediaType == MediaType.Movie && query.TmdbId is not null);

        results.AddRange(data.EnumerateArray().Select(item => MapResult(item, byId)).OfType<SubtitleCandidate>());
        return results;
    }

    private static SubtitleCandidate? MapResult(JsonElement item, bool byId)
    {
        if (!item.TryGetProperty("attributes", out var a)) return null;
        if (!a.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0) return null;
        var file = files[0];
        var fileId = Raw(file, "file_id");
        var language = Languages.Normalize(Str(a, "language"));
        if (fileId is null || language is null) return null;

        var release = Str(a, "release");
        var fileName = Str(file, "file_name");
        var candidate = new SubtitleCandidate
        {
            Provider = ProviderName,
            Payload = fileId,
            Language = language,
            ReleaseNames = new[] { release, fileName }.Where(n => !string.IsNullOrWhiteSpace(n)).Cast<string>().Distinct().ToList(),
            FileName = fileName,
            HearingImpaired = Bool(a, "hearing_impaired"),
            Forced = Bool(a, "foreign_parts_only"),
            HashMatch = Bool(a, "moviehash_match"),
            AiTranslated = Bool(a, "ai_translated") || Bool(a, "machine_translated"),
            TrustedUploader = Bool(a, "from_trusted"),
            Downloads = Int(Raw(a, "download_count")) ?? 0,
            MatchedById = byId,
        };
        return a.TryGetProperty("feature_details", out var feature) && feature.ValueKind == JsonValueKind.Object
            ? candidate with
            {
                SeasonNumber = Int(Raw(feature, "season_number")),
                EpisodeNumber = Int(Raw(feature, "episode_number")),
                FeatureTitle = Str(feature, "parent_title") ?? Str(feature, "movie_name") ?? Str(feature, "title"),
                FeatureYear = Int(Raw(feature, "year")),
            }
            : candidate;
    }

    public async Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default)
    {
        var session = await LoginAsync(settings, ct);
        var baseUrl = session?.BaseUrl ?? DefaultBaseUrl;
        using var request = NewRequest(HttpMethod.Post, baseUrl + "download", settings);
        request.Content = Json(new JsonObject { ["file_id"] = int.Parse(candidate.Payload, CultureInfo.InvariantCulture) });
        if (session is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Value.Token);

        using var response = await SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsBoundedStreamAsync(MaxResponseBytes, ct), cancellationToken: ct);
        var link = Str(doc.RootElement, "link") ?? throw new SubtitleProviderException("OpenSubtitles returned no download link");
        if (!IsTrustedLink(link)) throw new SubtitleProviderException("OpenSubtitles returned a download link to an unexpected address");
        var fileName = Str(doc.RootElement, "file_name") ?? candidate.FileName ?? "subtitle.srt";

        using var fileRequest = new HttpRequestMessage(HttpMethod.Get, link);
        using var fileResponse = await SendAsync(fileRequest, ct, HttpCompletionOption.ResponseHeadersRead);
        if (!fileResponse.IsSuccessStatusCode)
            throw new SubtitleProviderException($"Subtitle download failed with HTTP {(int)fileResponse.StatusCode}");
        byte[] bytes;
        try
        {
            bytes = await fileResponse.Content.ReadAsByteArrayAsync(BoundedContent.MaxSubtitleBytes, ct);
        }
        catch (ResponseTooLargeException ex)
        {
            throw new SubtitleProviderException($"Subtitle download failed: {ex.Message}");
        }
        var ext = Path.GetExtension(fileName);
        return new SubtitleContent(bytes, string.IsNullOrEmpty(ext) ? ".srt" : ext.ToLowerInvariant());
    }

    /// <summary>
    /// Addresses in the API's answers are only used on OpenSubtitles' own hosts (or the configured API's), so a tampered
    /// answer can't send requests, or the login token, elsewhere.
    /// </summary>
    private bool IsTrustedLink(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)) return false;
        var api = new Uri(DefaultBaseUrl);
        if (uri.Scheme == api.Scheme && uri.Authority.Equals(api.Authority, StringComparison.OrdinalIgnoreCase)) return true;
        return uri.Scheme == Uri.UriSchemeHttps && Array.Exists(TrustedDomains, d =>
            uri.Host.Equals(d, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] TrustedDomains = ["opensubtitles.com", "opensubtitles.org"];

    public async Task<string> TestAsync(SubtitleSettings settings, CancellationToken ct = default)
    {
        EnsureConfigured(settings);

        if (!string.IsNullOrWhiteSpace(Config(settings).Username))
        {
            // A fresh login, with the (possibly new) credentials.
            var session = await LoginAsync(settings, ct, fresh: true);
            using var request = NewRequest(HttpMethod.Get, session!.Value.BaseUrl + "infos/user", settings);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Value.Token);
            using var response = await SendAsync(request, ct);
            await EnsureSuccessAsync(response, ct);
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsBoundedStreamAsync(MaxResponseBytes, ct), cancellationToken: ct);
            var user = doc.RootElement.TryGetProperty("data", out var d) ? d : default;
            var remaining = user.ValueKind == JsonValueKind.Object ? Raw(user, "remaining_downloads") : null;
            return remaining is null ? "Logged in" : $"Logged in · {remaining} downloads left today";
        }

        using var formats = NewRequest(HttpMethod.Get, DefaultBaseUrl + "infos/formats", settings);
        using var check = await SendAsync(formats, ct);
        await EnsureSuccessAsync(check, ct);
        return "API key OK (anonymous: limited daily downloads)";
    }

    private async Task<(string User, string Token, string BaseUrl, DateTimeOffset Expires)?> LoginAsync(SubtitleSettings settings, CancellationToken ct, bool fresh = false)
    {
        var os = Config(settings);
        if (string.IsNullOrWhiteSpace(os.Username) || string.IsNullOrEmpty(os.Password)) return null;

        await _loginLock.WaitAsync(ct);
        try
        {
            if (fresh) _session = null;
            if (_session is { } s && s.User == os.Username && s.Expires > DateTimeOffset.UtcNow) return s;

            using var request = NewRequest(HttpMethod.Post, DefaultBaseUrl + "login", settings);
            request.Content = Json(new JsonObject { ["username"] = os.Username, ["password"] = os.Password });
            using var response = await SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new SubtitleProviderException("OpenSubtitles rejected the username or password");
            await EnsureSuccessAsync(response, ct);

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsBoundedStreamAsync(MaxResponseBytes, ct), cancellationToken: ct);
            var token = Str(doc.RootElement, "token") ?? throw new SubtitleProviderException("OpenSubtitles login returned no token");
            var host = Str(doc.RootElement, "base_url");
            // The API may direct logged-in users to another host (e.g. vip-api.opensubtitles.com).
            var baseUrl = !string.IsNullOrEmpty(host) && configuration["OpenSubtitles:BaseUrl"] is null && IsTrustedLink($"https://{host.Trim('/')}/")
                ? $"https://{host.Trim('/')}/api/v1/"
                : DefaultBaseUrl;
            var session = (os.Username, token, baseUrl, DateTimeOffset.UtcNow.AddHours(23));
            _session = session;
            return session;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private static HttpRequestMessage NewRequest(HttpMethod method, string url, SubtitleSettings settings)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("Api-Key", Config(settings).ApiKey);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    /// <summary>A body without serializing a type of this plugin, which would keep the plugin in the serializer's caches after unloading.</summary>
    private static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        _backoff.ThrowIfBlocked(request);
        try
        {
            var response = await SubtitleHttp.CreateClient(httpClientFactory, HttpClientName).SendAsync(request, completion, ct);
            await _backoff.ObserveAsync(request, response, ct);
            return response;
        }
        catch (HttpRequestException ex)
        {
            throw new SubtitleProviderException($"Cannot reach OpenSubtitles: {PublicError.Describe(ex)}", ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string? message = null;
        try
        {
            await using var stream = await response.Content.ReadAsBoundedStreamAsync(64 * 1024, ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            message = Str(doc.RootElement, "message") ?? (doc.RootElement.TryGetProperty("errors", out var e) ? e.ToString() : null);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            // No readable error body: the status code alone describes the failure.
        }

        throw (int)response.StatusCode switch
        {
            401 or 403 => new SubtitleProviderException($"OpenSubtitles refused the request (check the API key){(message is null ? "" : $": {message}")}"),
            406 or 429 => new SubtitleProviderException($"OpenSubtitles quota or rate limit reached{(message is null ? "" : $": {message}")}"),
            _ => new SubtitleProviderException($"OpenSubtitles request failed with HTTP {(int)response.StatusCode}{(message is null ? "" : $": {message}")}"),
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;

    private static string? Raw(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int? Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    public void Dispose() => _loginLock.Dispose();
}
