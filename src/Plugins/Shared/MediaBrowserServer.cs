using System.Text.Json;
using System.Text.Json.Nodes;
using Krakarr.Core.Plugins;
using Microsoft.Extensions.Logging;

namespace Krakarr.MediaServers;

/// <summary>
/// The part of their API that Jellyfin and Emby share, from the Media Browser they both come from. Compiled into the plugin of
/// each, so that either works without the other. The settings are <c>url</c> and <c>apiKey</c>.
/// </summary>
public abstract class MediaBrowserServer(IHttpClientFactory httpFactory, ILogger logger) : HttpMediaServer(httpFactory)
{
    /// <summary>Search results are capped at <see cref="SearchLimit"/> slim items; this bound is generous for that.</summary>
    private const long MaxResponseBytes = 4 * 1024 * 1024;

    private const int SearchLimit = 25;

    /// <summary>A whole series' episodes with ids and user data: about 1 KB each, so room for several thousand.</summary>
    private const long MaxEpisodesBytes = 16 * 1024 * 1024;

    private const string NoUserData = "&EnableUserData=false";

    protected const MediaServerFeatures SharedFeatures = MediaServerFeatures.PlayStatus | MediaServerFeatures.Accounts;

    protected virtual void Authorize(HttpRequestMessage request, string apiKey) => request.Headers.TryAddWithoutValidation("X-Emby-Token", apiKey);

    public override Task<MediaServerTestResult> TestAsync(PluginValues settings, CancellationToken ct = default) =>
        GetAsync(settings, "System/Info", MaxResponseBytes, info => new MediaServerTestResult(true, Text(info, "ServerName"), Text(info, "Version")), ct);

    /// <summary>
    /// Reports the changed folders (<c>POST /Library/Media/Updated</c>) so the server rescans just those; when it rejects that, or
    /// everything is to be refreshed, refreshes the whole library (<c>POST /Library/Refresh</c>).
    /// </summary>
    public override async Task RefreshAsync(PluginValues settings, MediaServerRefreshBatch batch, CancellationToken ct = default)
    {
        if (!batch.Everything)
        {
            var updates = new JsonArray(batch.Folders.Select(f => (JsonNode)new JsonObject { ["Path"] = f, ["UpdateType"] = "Modified" }).ToArray());
            var request = Request(settings, HttpMethod.Post, "Library/Media/Updated");
            request.Content = new StringContent(new JsonObject { ["Updates"] = updates }.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            var status = await SendAsync(request, response => Task.FromResult(response.StatusCode), ct);
            if ((int)status is >= 200 and < 300) return;
            logger.LogInformation("{Server} answered HTTP {Status} to a folder refresh; refreshing the whole library", DisplayName, (int)status);
        }

        await SendAsync(Request(settings, HttpMethod.Post, "Library/Refresh"), response =>
        {
            EnsureSuccess(response);
            return Task.FromResult(true);
        }, ct);
    }

    public override async Task<MediaServerItem?> FindAsync(PluginValues settings, MediaServerLookup lookup, string? account, CancellationToken ct = default)
    {
        var user = account is null ? NoUserData : $"&UserId={Uri.EscapeDataString(account)}&EnableUserData=true";
        foreach (var term in lookup.Terms)
        {
            var query = $"Items?Recursive=true&IncludeItemTypes={lookup.Kind}&SearchTerm={Uri.EscapeDataString(term)}"
                + $"&Fields=ProviderIds&EnableImages=false{user}&Limit={SearchLimit}";
            var items = await GetAsync(settings, query, MaxResponseBytes, answer => Items(answer).Select(ToItem).ToList(), ct);
            if (MediaServerMatching.Match(items, lookup) is { } item) return item;
        }

        return null;
    }

    public override async Task<IReadOnlyList<MediaServerItem>> EpisodesAsync(PluginValues settings, MediaServerItem series, int? season, string? account, CancellationToken ct = default)
    {
        var filters = new List<string>();
        if (season is { } number) filters.Add($"Season={number}");
        if (account is not null) filters.Add($"UserId={Uri.EscapeDataString(account)}");
        filters.Add("Fields=ProviderIds&EnableImages=false&EnableUserData=" + (account is null ? "false" : "true"));
        var query = $"Shows/{Uri.EscapeDataString(series.Id)}/Episodes?{string.Join('&', filters)}";
        return await GetAsync(settings, query, MaxEpisodesBytes, answer => Items(answer).Select(ToItem).ToList(), ct);
    }

    /// <summary>A play in the answer: of an episode, <see cref="SeriesId"/> is the series.</summary>
    private sealed record Played(MediaServerItem Item, bool Movie, string? SeriesId);

    /// <summary>Movies and episodes with a play date, finished or part-way. An episode gets its series' ids, read in one extra request.</summary>
    public override async Task<IReadOnlyList<RecentPlay>> RecentlyPlayedAsync(PluginValues settings, string? account, int limit, CancellationToken ct = default)
    {
        if (account is null) return [];
        var query = $"Items?UserId={Uri.EscapeDataString(account)}&Recursive=true&IncludeItemTypes=Movie,Episode&SortBy=DatePlayed&SortOrder=Descending"
            + $"&Fields=ProviderIds&EnableImages=false&EnableUserData=true&Limit={limit}";
        var played = await GetAsync(settings, query, MaxResponseBytes, answer => Items(answer)
            .Select(i => new Played(ToItem(i), Text(i, "Type") == "Movie", Text(i, "SeriesId")))
            .Where(p => p.Item.Play?.LastPlayed is not null)
            .ToList(), ct);

        var seriesIds = played.Where(p => !p.Movie).Select(p => p.SeriesId).OfType<string>().Distinct().ToList();
        var series = new Dictionary<string, MediaServerItem>();
        if (seriesIds.Count > 0)
        {
            var ids = string.Join(',', seriesIds.Select(Uri.EscapeDataString));
            foreach (var item in await GetAsync(settings, $"Items?Ids={ids}&Fields=ProviderIds&EnableImages=false{NoUserData}", MaxResponseBytes, answer => Items(answer).Select(ToItem).ToList(), ct))
                series.TryAdd(item.Id, item);
        }

        var result = new List<RecentPlay>(played.Count);
        foreach (var (item, movie, seriesId) in played)
        {
            var play = item.Play!;
            if (movie)
                result.Add(new(MediaServerTitleKind.Movie, item.ProviderIds!, null, null, play.LastPlayed!.Value, play.Played));
            else if (seriesId is not null && series.TryGetValue(seriesId, out var show))
                result.Add(new(MediaServerTitleKind.Series, show.ProviderIds!, item.SeasonNumber, item.EpisodeNumber, play.LastPlayed!.Value, play.Played));
        }

        return result;
    }

    public override async Task<IReadOnlyList<MediaServerUser>> AccountsAsync(PluginValues settings, CancellationToken ct = default) =>
        await GetAsync(settings, "Users", MaxResponseBytes, answer => List(answer)
            .Select(u => new MediaServerUser(Text(u, "Id") ?? "", Text(u, "Name")))
            .Where(u => u.Id.Length > 0)
            .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .ToList(), ct);

    private HttpRequestMessage Request(PluginValues settings, HttpMethod method, string relative)
    {
        var request = new HttpRequestMessage(method, Address(settings, relative));
        Authorize(request, settings.Text("apiKey")!.Trim());
        return request;
    }

    /// <summary>
    /// Reads the answer as a document: deserializing it into types of the plugin would leave them in the serializer's caches, and
    /// the plugin could never be freed.
    /// </summary>
    private Task<T> GetAsync<T>(PluginValues settings, string relative, long maxBytes, Func<JsonElement, T> read, CancellationToken ct) =>
        ReadAsync(Request(settings, HttpMethod.Get, relative), maxBytes, async body =>
        {
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            return read(document.RootElement);
        }, ct);

    private static IEnumerable<JsonElement> Items(JsonElement answer) => Property(answer, "Items") is { } items ? List(items) : [];

    private static IEnumerable<JsonElement> List(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    private static MediaServerItem ToItem(JsonElement item) => new(Text(item, "Id") ?? "", Text(item, "Name"), (int?)Number(item, "ProductionYear"), ProviderIds(item),
        (int?)Number(item, "ParentIndexNumber"), (int?)Number(item, "IndexNumber"), (int?)Number(item, "IndexNumberEnd"), Play(item), Text(item, "ServerId"));

    private static Dictionary<string, string?> ProviderIds(JsonElement item)
    {
        var ids = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (Property(item, "ProviderIds") is not { ValueKind: JsonValueKind.Object } values) return ids;
        foreach (var id in values.EnumerateObject())
        {
            if (id.Value.ValueKind == JsonValueKind.String) ids.TryAdd(id.Name, id.Value.GetString());
        }

        return ids;
    }

    private static MediaServerPlay? Play(JsonElement item)
    {
        if (Property(item, "UserData") is not { ValueKind: JsonValueKind.Object } data) return null;
        var lastPlayed = Property(data, "LastPlayedDate") is { ValueKind: JsonValueKind.String } date && date.TryGetDateTimeOffset(out var at) ? at : (DateTimeOffset?)null;
        return MediaServerPlay.From(Property(data, "Played") is { ValueKind: JsonValueKind.True }, (int?)Number(data, "PlayCount") ?? 0,
            Number(data, "PlaybackPositionTicks") ?? 0, Number(item, "RunTimeTicks"), lastPlayed);
    }

    private static JsonElement? Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) ? found : null;

    private static string? Text(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static long? Number(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var v) ? v : null;
}
