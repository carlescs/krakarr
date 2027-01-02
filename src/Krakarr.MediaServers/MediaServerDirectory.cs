using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.MediaServers.Plugins;

namespace Krakarr.MediaServers;

/// <summary>A media server that is set up, with its plugin loaded.</summary>
public sealed record ConnectedMediaServer(IMediaServer Server, MediaServerConnection Connection)
{
    public bool Can(MediaServerFeatures feature) => Server.Descriptor.Features.HasFlag(feature);
}

/// <summary>The media servers there are and those in use. They come and go with their plugins, so look them up each time.</summary>
public sealed class MediaServerDirectory(MediaServerPlugins plugins, ISettingsService settings)
{
    public IReadOnlyList<IMediaServer> Servers => plugins.Providers;

    /// <summary>The media server with this name; null while its plugin isn't loaded.</summary>
    public IMediaServer? Find(string name) => Servers.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The servers that can be talked to, by name.</summary>
    public async Task<IReadOnlyList<ConnectedMediaServer>> ConnectedAsync(CancellationToken ct = default)
    {
        var connections = (await settings.GetAsync<MediaServersSettings>(ct)).Servers;
        return Servers
            .Where(s => connections.TryGetValue(s.Name, out var c) && Problem(s, c.Settings) is null)
            .Select(s => new ConnectedMediaServer(s, connections[s.Name]))
            .OrderBy(s => s.Server.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Why <paramref name="server"/> can't be used with these settings, or null.</summary>
    public static string? Problem(IMediaServer server, PluginValues settings)
    {
        var fields = server.Descriptor.Fields;
        if (PluginFields.Problem(fields, settings) is { } problem) return problem;
        var missing = fields.FirstOrDefault(f => f.Required && !settings.Has(f.Key));
        return missing is null ? server.Problem(settings) : $"{server.DisplayName} needs: {missing.Label}";
    }
}
