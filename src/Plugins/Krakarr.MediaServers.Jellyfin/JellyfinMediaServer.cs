using System.Net.Http.Headers;
using Krakarr.Core.Plugins;
using Microsoft.Extensions.Logging;

namespace Krakarr.MediaServers.Jellyfin;

/// <summary>Jellyfin: https://api.jellyfin.org</summary>
public sealed class JellyfinMediaServer(IHttpClientFactory httpFactory, ILogger<JellyfinMediaServer> logger) : MediaBrowserServer(httpFactory, logger)
{
    public override string Name => "jellyfin";
    public override string DisplayName => "Jellyfin";

    public override MediaServerDescriptor Descriptor { get; } = new(
        [
            new() { Key = "url", Label = "URL", Type = PluginFieldType.Url, Placeholder = "https://jellyfin.example.com", Hint = "How Krakarr reaches Jellyfin. On your own network that is usually plain http and port 8096.", Required = true },
            // Not an address to connect to, so changing it doesn't ask for the key again.
            new() { Key = "publicUrl", Label = "Public URL (optional)", Placeholder = "https://jellyfin.example.com", Hint = "What the browser opens, when it differs from the URL above." },
            new() { Key = "apiKey", Label = "API key", Type = PluginFieldType.Secret, Hint = "Jellyfin → Dashboard → API Keys.", Required = true },
        ],
        SharedFeatures | MediaServerFeatures.Links,
        "Downloaded movies and series get an Open in Jellyfin button, for every user.");

    public override string? Problem(PluginValues settings) =>
        settings.Text("publicUrl") is { } url && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") ? "Public URL must be an absolute http(s) URL" : null;

    protected override void Authorize(HttpRequestMessage request, string apiKey)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("MediaBrowser", $"Token=\"{apiKey}\"");
        base.Authorize(request, apiKey); // servers older than 10.9
    }

    /// <summary>The item's details page in the web client.</summary>
    public override string? LinkTo(PluginValues settings, MediaServerItem item)
    {
        var address = (settings.Text("publicUrl") ?? settings.Text("url")!).Trim().TrimEnd('/');
        var server = string.IsNullOrEmpty(item.ServerId) ? "" : "&serverId=" + Uri.EscapeDataString(item.ServerId);
        return $"{address}/web/#/details?id={Uri.EscapeDataString(item.Id)}{server}";
    }
}
