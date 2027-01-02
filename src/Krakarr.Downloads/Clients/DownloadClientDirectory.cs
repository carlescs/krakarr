using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;

namespace Krakarr.Downloads.Clients;

/// <summary>The external download clients there are right now, and the rules for their settings. They come and go with their plugins, so look them up each time.</summary>
public class DownloadClientDirectory(DownloadClientPlugins? plugins)
{
    /// <summary>Overridable so tests can use clients that aren't plugins.</summary>
    public virtual IReadOnlyList<IDownloadClient> Clients => plugins?.Providers ?? [];

    /// <summary>The client with this name; null while its plugin isn't loaded.</summary>
    public IDownloadClient? Find(string name) => Clients.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why <paramref name="client"/> can't be used with these settings, or null.</summary>
    public static string? Problem(IDownloadClient client, PluginValues settings)
    {
        var fields = client.Descriptor.Fields;
        if (PluginFields.Problem(fields, settings) is { } problem) return problem;
        var missing = fields.FirstOrDefault(f => f.Required && !settings.Has(f.Key));
        return missing is null ? client.Problem(settings) : $"{client.DisplayName} needs: {missing.Label}";
    }

    /// <summary>A copy for the API, without secrets.</summary>
    public DownloadClientSettings Hide(DownloadClientSettings settings) => settings with
    {
        Clients = settings.Clients.ToDictionary(c => c.Key, c => c.Value with { Settings = PluginFields.Hide(Find(c.Key)?.Descriptor.Fields, c.Value.Settings) ?? [] }),
    };

    /// <summary>
    /// The settings to use: <paramref name="incoming"/>, with masked secrets filled in from <paramref name="stored"/>. What was set up
    /// for a client whose plugin isn't loaded stays as it is.
    /// </summary>
    public DownloadClientSettings Restore(DownloadClientSettings incoming, DownloadClientSettings stored)
    {
        var clients = new Dictionary<string, DownloadClientConnection>();
        foreach (var (key, connection) in (incoming.Clients ?? []).Where(c => c.Value is not null))
        {
            var client = Find(key);
            var name = client?.Name ?? key;
            var old = stored.Clients.GetValueOrDefault(name);
            if (client is null)
            {
                if (old is not null) clients[name] = old;
                continue;
            }

            clients[name] = connection with
            {
                Settings = PluginFields.Restore(client.Descriptor.Fields, connection.Settings, old?.Settings) ?? [],
                Category = Clean(connection.Category),
                SavePath = Clean(connection.SavePath),
                RemotePathPrefix = Clean(connection.RemotePathPrefix),
                LocalPathPrefix = Clean(connection.LocalPathPrefix),
            };
        }

        return incoming with { Client = Clean(incoming.Client)?.ToLowerInvariant() ?? DownloadClients.Embedded, Clients = clients };
    }

    /// <summary>Why the result of <see cref="Restore"/> can't be saved, or null. Only the selected client has to be set up completely.</summary>
    public string? Problem(DownloadClientSettings settings)
    {
        foreach (var (name, connection) in settings.Clients)
        {
            if (Find(name) is { } client && PluginFields.Problem(client.Descriptor.Fields, connection.Settings) is { } problem) return $"{client.DisplayName}: {problem}";
        }

        if (settings.Client == DownloadClients.Embedded) return null;
        if (Find(settings.Client) is not { } selected)
        {
            // Other settings can still be saved while the plugin of the selected client isn't loaded.
            return settings.Clients.ContainsKey(settings.Client) ? null : $"There is no download client '{settings.Client}' to choose";
        }

        return selected.Descriptor.Features.HasFlag(DownloadClientFeatures.Torrents)
            ? Problem(selected, settings.Clients.GetValueOrDefault(settings.Client)?.Settings ?? [])
            : $"{selected.DisplayName} can't download torrents";
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
