using System.Text.Json;
using System.Xml;
using Krakarr.Core.Http;
using Krakarr.Core.Plugins;

namespace Krakarr.MediaServers;

/// <summary>A media server with an HTTP API, whose address is the setting <c>url</c>.</summary>
public abstract class HttpMediaServer(IHttpClientFactory httpFactory) : IMediaServer
{
    public const string HttpClientName = "mediaservers";

    public abstract string Name { get; }
    public abstract string DisplayName { get; }
    public abstract MediaServerDescriptor Descriptor { get; }

    public virtual string? Problem(PluginValues settings) => null;

    public abstract Task<MediaServerTestResult> TestAsync(PluginValues settings, CancellationToken ct = default);
    public abstract Task RefreshAsync(PluginValues settings, MediaServerRefreshBatch batch, CancellationToken ct = default);

    public virtual Task<MediaServerItem?> FindAsync(PluginValues settings, MediaServerLookup lookup, string? account, CancellationToken ct = default) =>
        Task.FromResult<MediaServerItem?>(null);

    public virtual Task<IReadOnlyList<MediaServerItem>> EpisodesAsync(PluginValues settings, MediaServerItem series, int? season, string? account, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MediaServerItem>>([]);

    public virtual Task<IReadOnlyList<RecentPlay>> RecentlyPlayedAsync(PluginValues settings, string? account, int limit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RecentPlay>>([]);

    public virtual Task<IReadOnlyList<MediaServerUser>> AccountsAsync(PluginValues settings, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MediaServerUser>>([]);

    public virtual string? LinkTo(PluginValues settings, MediaServerItem item) => null;

    /// <summary>A path of the API below the server's address, which may have a path of its own.</summary>
    protected static Uri Address(PluginValues settings, string relative) => new(new Uri(settings.Text("url")!.Trim().TrimEnd('/') + "/"), relative);

    /// <summary>Sends a request and reads its answer; whatever goes wrong comes out as a <see cref="MediaServerException"/>.</summary>
    /// <param name="request">Disposed of here.</param>
    /// <param name="read">Gets the answer with only its headers read, whatever its status.</param>
    /// <param name="ct">Cancels the request.</param>
    protected async Task<T> SendAsync<T>(HttpRequestMessage request, Func<HttpResponseMessage, Task<T>> read, CancellationToken ct)
    {
        try
        {
            using (request)
            using (var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                return await read(response);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or XmlException or IOException or ResponseTooLargeException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new MediaServerException(PublicError.Describe(ex));
        }
    }

    /// <summary>Like <see cref="SendAsync{T}"/>, for the body of a successful answer of at most <paramref name="maxBytes"/>.</summary>
    protected Task<T> ReadAsync<T>(HttpRequestMessage request, long maxBytes, Func<Stream, Task<T>> read, CancellationToken ct) =>
        SendAsync(request, async response =>
        {
            EnsureSuccess(response);
            await using var body = await response.Content.ReadAsBoundedStreamAsync(maxBytes, ct);
            return await read(body);
        }, ct);

    protected void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) throw new MediaServerException($"{DisplayName} answered HTTP {(int)response.StatusCode}");
    }
}
