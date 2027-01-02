using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.MediaServers.Plugins;

/// <summary>Media server plugins an admin unloaded, by id.</summary>
public sealed record MediaServerPluginSettings : IPluginSettings
{
    public static string SectionKey => "mediaservers.plugins";

    public List<string> Unloaded { get; init; } = [];
}

/// <summary>The media servers Krakarr can work with, which all come from plugins (see <see cref="PluginHost{TProvider, TSettings}"/>).</summary>
public sealed class MediaServerPlugins(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger<MediaServerPlugins> logger)
    : PluginHost<IMediaServer, MediaServerPluginSettings>(paths, scopes, services, logger)
{
    public override string Kind => "mediaservers";
    public override string Label => "media server";
    public override string SettingsLink => "/settings/media-servers";

    public override async Task<bool> InUseAsync(ISettingsService settings, CancellationToken ct = default) =>
        (await settings.GetAsync<MediaServersSettings>(ct)).Servers.Count > 0;

    protected override string NameOf(IMediaServer provider) => provider.Name;

    protected override PluginProxy Wrap(LoadedPlugin plugin, IMediaServer provider) => new PluginMediaServer(plugin, provider, logger);
}

/// <summary>A plugin's media server as the rest of Krakarr sees it.</summary>
internal sealed class PluginMediaServer : PluginProxy, IMediaServer
{
    private readonly IMediaServer _inner;

    public PluginMediaServer(LoadedPlugin plugin, IMediaServer inner, ILogger logger) : base(plugin, inner.Name, inner.DisplayName, logger)
    {
        _inner = inner;
        // Copied, so the plugin can't change it after it was checked.
        var descriptor = inner.Descriptor;
        Descriptor = descriptor with { Fields = descriptor.Fields.Select(f => f with { Options = f.Options?.ToList() }).ToList() };
        if (PluginFields.DeclarationProblem(Descriptor.Fields) is { } problem) throw new PluginLoadException($"The media server '{Name}' can't be used: {problem}.");
    }

    public MediaServerDescriptor Descriptor { get; }

    public string? Problem(PluginValues settings) => Ask(() => _inner.Problem(settings), "settings check");

    public Task<MediaServerTestResult> TestAsync(PluginValues settings, CancellationToken ct = default) => CallAsync(() => _inner.TestAsync(settings, ct), ct);

    public Task RefreshAsync(PluginValues settings, MediaServerRefreshBatch batch, CancellationToken ct = default) =>
        CallAsync(async () =>
        {
            await _inner.RefreshAsync(settings, batch, ct);
            return true;
        }, ct);

    public Task<MediaServerItem?> FindAsync(PluginValues settings, MediaServerLookup lookup, string? account, CancellationToken ct = default) =>
        CallAsync(() => _inner.FindAsync(settings, lookup, account, ct), ct);

    public Task<IReadOnlyList<MediaServerItem>> EpisodesAsync(PluginValues settings, MediaServerItem series, int? season, string? account, CancellationToken ct = default) =>
        ListAsync(() => _inner.EpisodesAsync(settings, series, season, account, ct), ct);

    public Task<IReadOnlyList<RecentPlay>> RecentlyPlayedAsync(PluginValues settings, string? account, int limit, CancellationToken ct = default) =>
        ListAsync(() => _inner.RecentlyPlayedAsync(settings, account, limit, ct), ct);

    public Task<IReadOnlyList<MediaServerUser>> AccountsAsync(PluginValues settings, CancellationToken ct = default) =>
        ListAsync(() => _inner.AccountsAsync(settings, ct), ct);

    public string? LinkTo(PluginValues settings, MediaServerItem item) => Ask(() => _inner.LinkTo(settings, item), "link");

    /// <summary>Copies the answer, so that a list of the plugin's own isn't read (or cached) after the call.</summary>
    private Task<IReadOnlyList<T>> ListAsync<T>(Func<Task<IReadOnlyList<T>>> call, CancellationToken ct) =>
        CallAsync<IReadOnlyList<T>>(async () => (await call()).ToList(), ct);

    protected override Exception Failure(string message) => new MediaServerException(message);

    protected override bool IsFailure(Exception ex) => ex is MediaServerException;
}
