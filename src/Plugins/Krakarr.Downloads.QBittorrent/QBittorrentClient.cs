using System.Text.Json;
using Krakarr.Core.Plugins;
using Krakarr.Downloads.Clients;

namespace Krakarr.Downloads.QBittorrent;

/// <summary>
/// An external qBittorrent, driven through its WebUI API. Every torrent Krakarr adds gets the configured tag, and only torrents
/// with that tag are listed.
/// </summary>
public sealed class QBittorrentClient(IHttpClientFactory httpFactory) : IDownloadClient, IDisposable
{
    private const string DefaultTag = "krakarr";

    private readonly Lock _lock = new();
    private QBittorrentApi? _api;

    public string Name => "qbittorrent";
    public string DisplayName => "qBittorrent";

    public DownloadClientDescriptor Descriptor { get; } = new(
        [
            new() { Key = "url", Label = "WebUI URL", Type = PluginFieldType.Url, Placeholder = "https://qbittorrent.example.com", Required = true, Hint = "How Krakarr reaches qBittorrent's WebUI. On your own network that is usually plain http and port 8080." },
            new() { Key = "username", Label = "Username", Placeholder = "admin" },
            new() { Key = "password", Label = "Password", Type = PluginFieldType.Secret },
            new() { Key = "apiKey", Label = "API key (optional)", Type = PluginFieldType.Secret, Placeholder = "qbt_…", Hint = "qBittorrent 5.2+ (Options → WebUI → API key). When set, it is used instead of the username and password." },
            new() { Key = "tag", Label = "Tag", Default = DefaultTag, Placeholder = DefaultTag, Required = true, Hint = "Krakarr tags every torrent it adds and only shows and manages torrents with this tag." },
        ],
        DownloadClientFeatures.Torrents | DownloadClientFeatures.SeedLimits,
        "Use an existing qBittorrent via its WebUI; only tagged torrents are managed.");

    private static string Tag(PluginValues settings) => settings.Text("tag")!;

    public string? Problem(PluginValues settings) => Tag(settings).Contains(',') ? "The tag can't contain a comma" : null;

    public string? Scope(PluginValues settings) => settings.Text("tag") is { } tag ? $"tag {tag}" : null;

    public async Task<DownloadClientTestResult> TestAsync(PluginValues settings, CancellationToken ct = default)
    {
        using var api = new QBittorrentApi(httpFactory, QbtLogin.From(settings));
        await api.LoginAsync(ct);
        var version = await api.GetVersionAsync(ct);
        var webApi = await api.GetWebApiVersionAsync(ct);
        var tag = Tag(settings);
        await api.CreateTagAsync(tag, ct);
        var count = (await api.GetTorrentsAsync(tag, ct)).Count;
        return new DownloadClientTestResult(true, $"qBittorrent {version} (WebAPI {webApi})", $"{count} torrent(s) currently tagged '{tag}'");
    }

    public Task<IReadOnlyList<ClientDownload>> ListAsync(PluginValues settings, CancellationToken ct = default) => Api(settings).GetTorrentsAsync(Tag(settings), ct);

    public async Task<string?> AddAsync(PluginValues settings, NewDownload download, CancellationToken ct = default)
    {
        var api = Api(settings);
        var tag = Tag(settings);
        await api.CreateTagAsync(tag, ct);
        if (!string.IsNullOrWhiteSpace(download.Category)) await api.CreateCategoryAsync(download.Category, ct);
        await api.AddAsync(download, tag, ct);
        return null; // the ID of a hybrid torrent isn't its v1 hash, which is all a magnet link may have
    }

    public Task PauseAsync(PluginValues settings, string id, CancellationToken ct = default) => Api(settings).PauseAsync(id, ct);

    public Task ResumeAsync(PluginValues settings, string id, CancellationToken ct = default) => Api(settings).ResumeAsync(id, ct);

    public Task RemoveAsync(PluginValues settings, string id, bool deleteData, CancellationToken ct = default) => Api(settings).DeleteAsync(id, deleteData, ct);

    public Task<IReadOnlyList<ClientFile>> FilesAsync(PluginValues settings, string id, CancellationToken ct = default) => Api(settings).GetFilesAsync(id, ct);

    public async Task<TorrentDetails?> DetailsAsync(PluginValues settings, string id, TorrentStatus status, CancellationToken ct = default)
    {
        var api = Api(settings);
        var hash = Uri.EscapeDataString(id);
        var version = await OptionalAsync(() => api.GetVersionAsync(ct));
        using var info = await api.GetJsonAsync($"api/v2/torrents/info?hashes={hash}", ct);
        using var props = await api.GetJsonAsync($"api/v2/torrents/properties?hash={hash}", ct);
        using var files = await api.GetJsonAsync($"api/v2/torrents/files?hash={hash}", ct);
        using var trackers = await api.GetJsonAsync($"api/v2/torrents/trackers?hash={hash}", ct);
        using var peers = await OptionalAsync(() => api.GetJsonAsync($"api/v2/sync/torrentPeers?hash={hash}&rid=0", ct));
        using var pieces = await OptionalAsync(() => api.GetJsonAsync($"api/v2/torrents/pieceStates?hash={hash}", ct));
        using var webSeeds = await OptionalAsync(() => api.GetJsonAsync($"api/v2/torrents/webseeds?hash={hash}", ct));

        return QBittorrentDetails.Map(status, version, new(info.RootElement.EnumerateArray().FirstOrDefault(), props.RootElement, files.RootElement,
            trackers.RootElement, peers?.RootElement, pieces?.RootElement, webSeeds?.RootElement));
    }

    /// <summary>For what older versions of qBittorrent don't tell.</summary>
    private static async Task<T?> OptionalAsync<T>(Func<Task<T>> call) where T : class
    {
        try
        {
            return await call();
        }
        catch (DownloadClientException)
        {
            return null;
        }
    }

    /// <summary>The session of the last call, or a new one when the address or the credentials changed.</summary>
    private QBittorrentApi Api(PluginValues settings)
    {
        var login = QbtLogin.From(settings);
        lock (_lock)
        {
            if (_api?.Login != login) _api = new QBittorrentApi(httpFactory, login);
            return _api;
        }
    }

    public void Dispose() => _api?.Dispose();
}
