using System.Globalization;
using System.Text.Json;
using Krakarr.Core.Http;
using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;
using Krakarr.Series;
using Microsoft.Extensions.Configuration;

namespace Krakarr.SceneMapping.TheXem;

/// <summary>TheXEM (thexem.info): scene numbering and scene names for series, keyed by TheTVDB id.</summary>
public sealed class TheXemProvider(IHttpClientFactory httpClientFactory, IConfiguration configuration) : ISceneMappingProvider
{
    /// <summary>Upper bound for one XEM answer; the mapping of a long anime is a few hundred KB.</summary>
    private const long MaxResponseBytes = 4 * 1024 * 1024;

    private readonly string _baseUrl = (configuration["Xem:BaseUrl"] ?? "https://thexem.info").TrimEnd('/') + "/";

    public string Name => "thexem";
    public string DisplayName => "TheXEM";

    public async Task<IReadOnlyList<Series.SceneMapping>> GetMappingsAsync(PluginValues settings, int tvdbId, CancellationToken ct = default)
    {
        using var doc = await GetAsync($"map/all?id={tvdbId.ToString(CultureInfo.InvariantCulture)}&origin=tvdb", ct);
        return doc is null ? [] : ParseMappings(doc.RootElement);
    }

    public async Task<IReadOnlyList<string>> GetNamesAsync(PluginValues settings, int tvdbId, CancellationToken ct = default)
    {
        using var doc = await GetAsync($"map/names?id={tvdbId.ToString(CultureInfo.InvariantCulture)}&origin=tvdb", ct);
        return doc is null ? [] : ParseNames(doc.RootElement);
    }

    /// <summary>The JSON answer, or null when XEM reports a failure (it answers "failure" for series it does not map).</summary>
    private async Task<JsonDocument?> GetAsync(string relative, CancellationToken ct)
    {
        var http = httpClientFactory.CreateClient(SceneMappingHttp.ClientName);
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(_baseUrl + relative, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new MetadataException($"Cannot reach TheXEM: {PublicError.Describe(ex)}", inner: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new MetadataException($"TheXEM request failed with HTTP {(int)response.StatusCode}", response.StatusCode);
            }

            JsonDocument doc;
            try
            {
                await using var body = await response.Content.ReadAsBoundedStreamAsync(MaxResponseBytes, ct);
                doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is JsonException or HttpRequestException or ResponseTooLargeException or IOException)
            {
                throw new MetadataException($"TheXEM returned an invalid response: {PublicError.Describe(ex)}", inner: ex);
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("result", out var result)
                && result.ValueKind == JsonValueKind.String
                && result.GetString() == "success")
            {
                return doc;
            }

            doc.Dispose();
            return null;
        }
    }

    /// <summary><c>{"data": [{"scene": {"season": 1, "episode": 13}, "tvdb": {"season": 2, "episode": 1}}, …]}</c></summary>
    internal static List<Series.SceneMapping> ParseMappings(JsonElement root)
    {
        var list = new List<Series.SceneMapping>();
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in data.EnumerateArray())
        {
            if (Numbers(item, "tvdb") is { } tvdb && Numbers(item, "scene") is { } scene)
            {
                list.Add(new Series.SceneMapping(tvdb.Season, tvdb.Episode, scene.Season, scene.Episode));
            }
        }

        return list;
    }

    /// <summary>
    /// <c>{"data": {"all": ["Name", …], "2": ["Season 2 name"]}}</c>; entries may also be objects whose keys are names
    /// (<c>{"Name": "us"}</c>). Every name is a name of the series.
    /// </summary>
    internal static List<string> ParseNames(JsonElement root)
    {
        var names = new List<string>();
        if (root.TryGetProperty("data", out var data)) Collect(data, names, depth: 0);
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void Collect(JsonElement e, List<string> names, int depth)
    {
        if (depth > 3) return;
        switch (e.ValueKind)
        {
            case JsonValueKind.String when !string.IsNullOrWhiteSpace(e.GetString()):
                names.Add(e.GetString()!.Trim());
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray()) Collect(item, names, depth + 1);
                break;
            case JsonValueKind.Object when depth == 0:
                // Keyed by season ("all", "1", …).
                foreach (var p in e.EnumerateObject()) Collect(p.Value, names, depth + 1);
                break;
            case JsonValueKind.Object:
                // {"Name": "language or season"}
                foreach (var p in e.EnumerateObject())
                {
                    if (!string.IsNullOrWhiteSpace(p.Name)) names.Add(p.Name.Trim());
                }

                break;
        }
    }

    private static (int Season, int Episode)? Numbers(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var p) || p.ValueKind != JsonValueKind.Object) return null;
        return Int(p, "season") is { } season && Int(p, "episode") is { } episode ? (season, episode) : null;
    }

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
