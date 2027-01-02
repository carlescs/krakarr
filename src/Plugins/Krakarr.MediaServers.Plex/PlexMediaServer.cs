using System.Globalization;
using System.Net.Http.Headers;
using System.Xml;
using System.Xml.Linq;
using Krakarr.Core.Plugins;
using Microsoft.Extensions.Logging;

namespace Krakarr.MediaServers.Plex;

/// <summary>A library section and the folders it covers; <see cref="Type"/> is "movie" or "show" for video libraries.</summary>
public sealed record PlexSection(string Key, string? Title, IReadOnlyList<string> Locations, string? Type = null);

/// <summary>A play in the history: the movie's or show's <c>ratingKey</c> in <see cref="TitleKey"/>.</summary>
public sealed record PlexPlay(bool Movie, string TitleKey, int? Season, int? Episode, DateTimeOffset ViewedAt);

/// <summary>Plex Media Server, asked as the owner of the token: play status is theirs.</summary>
public sealed class PlexMediaServer(IHttpClientFactory httpFactory, ILogger<PlexMediaServer> logger) : HttpMediaServer(httpFactory)
{
    /// <summary>The section list is a few hundred bytes per library.</summary>
    private const long MaxResponseBytes = 1024 * 1024;

    /// <summary>
    /// A show's episode list carries media and part details (a couple of KB per episode). It is read as a stream, keeping
    /// only a few attributes per item, so the bound only caps the transfer.
    /// </summary>
    private const long MaxItemsBytes = 64 * 1024 * 1024;

    /// <summary>Most items a single item list may hold (a show's episodes, or the titles matching a search).</summary>
    private const int MaxItems = 20_000;

    private const string SectionsPath = "library/sections";

    public override string Name => "plex";
    public override string DisplayName => "Plex";

    public override MediaServerDescriptor Descriptor { get; } = new(
        [
            new() { Key = "url", Label = "URL", Type = PluginFieldType.Url, Placeholder = "https://plex.example.com", Hint = "How Krakarr reaches Plex. On your own network that is usually plain http and port 32400.", Required = true },
            new() { Key = "token", Label = "Token", Type = PluginFieldType.Secret, Hint = "The server owner's X-Plex-Token.", Required = true },
        ],
        MediaServerFeatures.PlayStatus,
        "Play status is the token owner's, and shown to every user.");

    public override async Task<MediaServerTestResult> TestAsync(PluginValues settings, CancellationToken ct = default)
    {
        var root = (await GetXmlAsync(settings, "", ct)).Root;
        var sections = Sections(await GetXmlAsync(settings, SectionsPath, ct));
        return new(true, root?.Attribute("friendlyName")?.Value, root?.Attribute("version")?.Value, sections.Count == 0 ? "Connected, but Plex has no libraries yet" : null);
    }

    /// <summary>
    /// Refreshes, for each folder, the section whose location contains it (<c>/library/sections/{id}/refresh?path=</c>),
    /// or every section when everything is to be refreshed.
    /// </summary>
    public override async Task RefreshAsync(PluginValues settings, MediaServerRefreshBatch batch, CancellationToken ct = default)
    {
        var sections = Sections(await GetXmlAsync(settings, SectionsPath, ct));
        if (batch.Everything)
        {
            foreach (var section in sections) await RefreshSectionAsync(settings, section, null, ct);
            return;
        }

        foreach (var folder in batch.Folders)
        {
            if (Match(sections, folder) is { } section) await RefreshSectionAsync(settings, section, folder, ct);
            else logger.LogWarning("No Plex library contains {Path}; add a path mapping if Plex sees the library under another path", folder);
        }
    }

    /// <summary>Searches the movie or show libraries by title. A movie comes with its play state.</summary>
    public override async Task<MediaServerItem?> FindAsync(PluginValues settings, MediaServerLookup lookup, string? account, CancellationToken ct = default)
    {
        var (sectionType, itemType, element) = lookup.Kind == MediaServerTitleKind.Movie ? ("movie", 1, "Video") : ("show", 2, "Directory");
        var sections = Sections(await GetXmlAsync(settings, SectionsPath, ct)).Where(s => s.Type == sectionType).ToList();
        foreach (var term in lookup.Terms)
        {
            foreach (var section in sections)
            {
                var relative = $"{SectionsPath}/{Uri.EscapeDataString(section.Key)}/all?type={itemType}&includeGuids=1&title={Uri.EscapeDataString(term)}";
                if (MediaServerMatching.Match(await GetItemsAsync(settings, relative, ct, element), lookup) is { } item) return item;
            }
        }

        return null;
    }

    public override async Task<IReadOnlyList<MediaServerItem>> EpisodesAsync(PluginValues settings, MediaServerItem series, int? season, string? account, CancellationToken ct = default)
    {
        var episodes = await GetItemsAsync(settings, $"library/metadata/{Uri.EscapeDataString(series.Id)}/allLeaves?includeGuids=1", ct, "Video");
        return season is null ? episodes : episodes.Where(e => e.SeasonNumber == season).ToList();
    }

    /// <summary>
    /// What the token owner (account 1 on their own server) watched last. Plex only records finished views. Movies and shows are
    /// then read in one request for their ids.
    /// </summary>
    public override async Task<IReadOnlyList<RecentPlay>> RecentlyPlayedAsync(PluginValues settings, string? account, int limit, CancellationToken ct = default)
    {
        var relative = $"status/sessions/history/all?sort=viewedAt:desc&accountID=1&X-Plex-Container-Start=0&X-Plex-Container-Size={limit}";
        var plays = await ReadAsync(Request(settings, relative), MaxItemsBytes, async body =>
        {
            using var reader = Reader(body);
            return await ReadHistoryAsync(reader, limit);
        }, ct);
        if (plays.Count == 0) return [];

        var keys = plays.Select(p => p.TitleKey).Distinct().Select(Uri.EscapeDataString);
        var titles = (await GetItemsAsync(settings, $"library/metadata/{string.Join(',', keys)}?includeGuids=1", ct, "Video", "Directory")).ToDictionary(t => t.Id);
        return plays
            .Where(p => titles.ContainsKey(p.TitleKey))
            .Select(p => new RecentPlay(p.Movie ? MediaServerTitleKind.Movie : MediaServerTitleKind.Series, titles[p.TitleKey].ProviderIds!, p.Season, p.Episode, p.ViewedAt, true))
            .ToList();
    }

    /// <summary>Reads movie and episode plays from <c>/status/sessions/history/all</c>.</summary>
    public static async Task<List<PlexPlay>> ReadHistoryAsync(XmlReader reader, int limit)
    {
        var plays = new List<PlexPlay>();
        while (plays.Count < limit && await reader.ReadAsync())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 || reader.Name != "Video") continue;
            var type = reader.GetAttribute("type");
            if (Long(reader.GetAttribute("viewedAt")) is not { } viewedAt) continue;
            var key = type switch
            {
                "movie" => reader.GetAttribute("ratingKey"),
                "episode" => reader.GetAttribute("grandparentKey") is { } show ? show[(show.LastIndexOf('/') + 1)..] : null,
                _ => null,
            };
            if (string.IsNullOrEmpty(key)) continue;
            plays.Add(new(type == "movie", key, Int(reader.GetAttribute("parentIndex")), Int(reader.GetAttribute("index")), DateTimeOffset.FromUnixTimeSeconds(viewedAt)));
        }

        return plays;
    }

    /// <summary>
    /// Reads the items directly under the container that are one of <paramref name="elements"/> (<c>&lt;Video&gt;</c> or
    /// <c>&lt;Directory&gt;</c>): <c>&lt;Guid id="tmdb://1"/&gt;</c> children become provider ids, and
    /// <c>viewCount</c>, <c>viewOffset</c> and <c>lastViewedAt</c> the play state.
    /// </summary>
    public static async Task<List<MediaServerItem>> ReadItemsAsync(XmlReader reader, params string[] elements)
    {
        var items = new List<MediaServerItem>();
        while (items.Count < MaxItems && await reader.ReadAsync())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 || !elements.Contains(reader.Name)) continue;
            var key = reader.GetAttribute("ratingKey");
            var title = reader.GetAttribute("title");
            var year = Int(reader.GetAttribute("year"));
            var season = Int(reader.GetAttribute("parentIndex"));
            var index = Int(reader.GetAttribute("index"));
            var viewCount = Int(reader.GetAttribute("viewCount")) ?? 0;
            var lastViewed = Long(reader.GetAttribute("lastViewedAt")) is { } at ? DateTimeOffset.FromUnixTimeSeconds(at) : (DateTimeOffset?)null;
            var play = MediaServerPlay.From(viewCount > 0, viewCount, Long(reader.GetAttribute("viewOffset")) ?? 0, Long(reader.GetAttribute("duration")), lastViewed);
            var ids = await ReadGuidsAsync(reader);
            if (!string.IsNullOrEmpty(key)) items.Add(new(key, title, year, ids, season, index, null, play));
        }

        return items;
    }

    /// <summary>Reads the provider ids (<c>&lt;Guid id="tmdb://123"/&gt;</c>) of the item the reader is on, leaving it at its end.</summary>
    private static async Task<Dictionary<string, string?>> ReadGuidsAsync(XmlReader reader)
    {
        var ids = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (reader.IsEmptyElement) return ids;
        var depth = reader.Depth;
        while (await reader.ReadAsync() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == depth + 1 && reader.Name == "Guid"
                && reader.GetAttribute("id") is { } guid && guid.IndexOf("://", StringComparison.Ordinal) is var sep and > 0)
                ids.TryAdd(guid[..sep], guid[(sep + 3)..]);
        }

        return ids;
    }

    /// <summary>The section with the longest location that contains <paramref name="path"/>.</summary>
    public static PlexSection? Match(IEnumerable<PlexSection> sections, string path) =>
        sections
            .SelectMany(s => s.Locations.Select(l => (Section: s, Location: MediaServerPaths.Normalize(l))))
            .Where(x => x.Location is not null && MediaServerPaths.IsSameOrUnder(path, x.Location))
            .OrderByDescending(x => x.Location!.Length)
            .Select(x => x.Section)
            .FirstOrDefault();

    public static List<PlexSection> Sections(XDocument doc) =>
        doc.Root?.Elements("Directory")
            .Where(d => !string.IsNullOrEmpty(d.Attribute("key")?.Value))
            .Select(d => new PlexSection(d.Attribute("key")!.Value, d.Attribute("title")?.Value,
                d.Elements("Location").Select(l => l.Attribute("path")?.Value).OfType<string>().ToList(), d.Attribute("type")?.Value))
            .ToList() ?? [];

    private Task RefreshSectionAsync(PluginValues settings, PlexSection section, string? path, CancellationToken ct)
    {
        var relative = $"{SectionsPath}/{Uri.EscapeDataString(section.Key)}/refresh" + (path is null ? "" : "?path=" + Uri.EscapeDataString(path));
        return SendAsync(Request(settings, relative), response =>
        {
            EnsureSuccess(response);
            return Task.FromResult(true);
        }, ct);
    }

    private Task<List<MediaServerItem>> GetItemsAsync(PluginValues settings, string relative, CancellationToken ct, params string[] elements) =>
        ReadAsync(Request(settings, relative), MaxItemsBytes, async body =>
        {
            using var reader = Reader(body);
            return await ReadItemsAsync(reader, elements);
        }, ct);

    private Task<XDocument> GetXmlAsync(PluginValues settings, string relative, CancellationToken ct) =>
        ReadAsync(Request(settings, relative), MaxResponseBytes, async body =>
        {
            using var reader = Reader(body);
            return await XDocument.LoadAsync(reader, LoadOptions.None, ct);
        }, ct);

    private static XmlReader Reader(Stream body) =>
        XmlReader.Create(body, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true });

    private static HttpRequestMessage Request(PluginValues settings, string relative)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Address(settings, relative));
        request.Headers.TryAddWithoutValidation("X-Plex-Token", settings.Text("token")!.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        return request;
    }

    private static int? Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static long? Long(string? s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}
