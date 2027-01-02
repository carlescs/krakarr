using System.Globalization;
using System.Net;
using System.Text.Json;
using Krakarr.Core.Http;
using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Ratings.Omdb;

/// <summary>OMDb (omdbapi.com): IMDb, Rotten Tomatoes and Metacritic scores, and a few facts, by IMDb id. English only.</summary>
public sealed class OmdbProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration) : IRatingsProvider
{
    private const string ApiKey = "apiKey";

    /// <summary>An OMDb title is a couple of KB.</summary>
    private const long MaxResponseBytes = 256 * 1024;

    private readonly string _baseUrl = (configuration["Omdb:BaseUrl"] ?? "https://www.omdbapi.com").TrimEnd('/') + "/";

    public string Name => "omdb";
    public string DisplayName => "OMDb";

    public IReadOnlyList<PluginField> Fields =>
        [new PluginField { Key = ApiKey, Label = "API key", Type = PluginFieldType.Secret, Required = true, Hint = "Free at omdbapi.com. Free keys allow 1,000 requests a day." }];

    public async Task<RatingsLookup> LookupAsync(PluginValues settings, string imdbId, CancellationToken ct = default)
    {
        var key = settings.Text(ApiKey)?.Trim() ?? string.Empty;
        var url = $"{_baseUrl}?i={Uri.EscapeDataString(imdbId)}&plot=full&tomatoes=true&apikey={Uri.EscapeDataString(key)}";
        try
        {
            using var response = await httpClientFactory.CreateClient(RatingsModule.HttpClientName).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            // OMDb answers 401 both for an invalid key and for a spent daily limit.
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(RatingsOutcome.Refused);
            if (!response.IsSuccessStatusCode) throw new MetadataException($"OMDb returned HTTP {(int)response.StatusCode}", response.StatusCode);

            await using var body = await response.Content.ReadAsBoundedStreamAsync(MaxResponseBytes, ct);
            using var title = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            return Read(title.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new MetadataException($"OMDb can't be read: {PublicError.Describe(ex)}", inner: ex);
        }
    }

    private static RatingsLookup Read(JsonElement title)
    {
        if (string.Equals(Str(title, "Response"), "True", StringComparison.OrdinalIgnoreCase)) return new(RatingsOutcome.Found, Parse(title));

        bool Says(string text) => Str(title, "Error")?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
        // "Movie not found!" and "Incorrect IMDb ID." are definite answers; key and limit errors stop the refresh.
        if (Says("not found") || Says("Incorrect IMDb ID")) return new(RatingsOutcome.NotFound);
        if (Says("limit") || Says("API key")) return new(RatingsOutcome.Refused);
        throw new MetadataException($"OMDb answered: {Str(title, "Error") ?? "nothing"}");
    }

    private static RatingsInfo Parse(JsonElement title)
    {
        var imdb = double.TryParse(Str(title, "imdbRating"), NumberStyles.Float, CultureInfo.InvariantCulture, out var i) ? i : (double?)null;
        var votes = long.TryParse(Str(title, "imdbVotes")?.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null;
        var tomatoes = ParseInt(Rating(title, "Rotten Tomatoes")?.TrimEnd('%'));
        var meta = ParseInt(Str(title, "Metascore")) ?? ParseInt(Rating(title, "Metacritic")?.Split('/')[0]);
        // Only pass on genuine Rotten Tomatoes links; the UI falls back to a search for the title.
        var tomatoUrl = Uri.TryCreate(Str(title, "tomatoURL"), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
            && (u.Host == "rottentomatoes.com" || u.Host.EndsWith(".rottentomatoes.com", StringComparison.OrdinalIgnoreCase))
            ? u.ToString() : null;
        return new(imdb, votes, tomatoes, meta, RatingsInfo.Cut(tomatoUrl, RatingsInfo.UrlMaxLength),
            Text(title, "Rated", RatingsInfo.RatedMaxLength) is { } rated && !IsUnrated(rated) ? rated : null,
            Text(title, "Awards", RatingsInfo.AwardsMaxLength),
            Text(title, "BoxOffice", RatingsInfo.BoxOfficeMaxLength),
            Text(title, "Director", RatingsInfo.PeopleMaxLength),
            Text(title, "Writer", RatingsInfo.PeopleMaxLength),
            Text(title, "Plot", RatingsInfo.PlotMaxLength));
    }

    private static string? Rating(JsonElement title, string source) =>
        title.TryGetProperty("Ratings", out var ratings) && ratings.ValueKind == JsonValueKind.Array
            ? ratings.EnumerateArray().Where(r => string.Equals(Str(r, "Source"), source, StringComparison.OrdinalIgnoreCase)).Select(r => Str(r, "Value")).FirstOrDefault()
            : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? ParseInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>OMDb writes "N/A" for every missing value.</summary>
    private static string? Text(JsonElement title, string name, int max)
    {
        var text = Str(title, name)?.Trim();
        return string.IsNullOrEmpty(text) || text.Equals("N/A", StringComparison.OrdinalIgnoreCase) ? null : RatingsInfo.Cut(text, max);
    }

    private static bool IsUnrated(string rated) => rated.Equals("Not Rated", StringComparison.OrdinalIgnoreCase) || rated.Equals("Unrated", StringComparison.OrdinalIgnoreCase);
}
