using Krakarr.Core.Plugins;
using Microsoft.Extensions.Logging;

namespace Krakarr.MediaServers.Emby;

/// <summary>Emby: https://dev.emby.media</summary>
public sealed class EmbyMediaServer(IHttpClientFactory httpFactory, ILogger<EmbyMediaServer> logger) : MediaBrowserServer(httpFactory, logger)
{
    public override string Name => "emby";
    public override string DisplayName => "Emby";

    public override MediaServerDescriptor Descriptor { get; } = new(
        [
            new() { Key = "url", Label = "URL", Type = PluginFieldType.Url, Placeholder = "https://emby.example.com", Hint = "How Krakarr reaches Emby. On your own network that is usually plain http and port 8096.", Required = true },
            new() { Key = "apiKey", Label = "API key", Type = PluginFieldType.Secret, Hint = "Emby → Settings → Advanced → API Keys.", Required = true },
        ],
        SharedFeatures);
}
