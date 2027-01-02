using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Downloads.Clients;

/// <summary>Download client plugins an admin unloaded, by id.</summary>
public sealed record DownloadClientPluginSettings : IPluginSettings
{
    public static string SectionKey => "downloads.plugins";

    public List<string> Unloaded { get; init; } = [];
}

/// <summary>The external download clients, which all come from plugins (see <see cref="PluginHost{TProvider, TSettings}"/>).</summary>
public sealed class DownloadClientPlugins(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger<DownloadClientPlugins> logger)
    : PluginHost<IDownloadClient, DownloadClientPluginSettings>(paths, scopes, services, logger)
{
    public override string Kind => "downloads";
    public override string Label => "download client";
    public override string SettingsLink => "/settings/downloads";

    protected override IReadOnlyCollection<string> ReservedNames => [DownloadClients.Embedded, DownloadClients.Direct];

    public override async Task<bool> InUseAsync(ISettingsService settings, CancellationToken ct = default) =>
        DownloadClients.IsExternal((await settings.GetAsync<DownloadClientSettings>(ct)).Client);

    protected override string NameOf(IDownloadClient provider) => provider.Name;

    protected override PluginProxy Wrap(LoadedPlugin plugin, IDownloadClient provider) => new PluginDownloadClient(plugin, provider, logger);
}

/// <summary>A plugin's download client as the rest of Krakarr sees it.</summary>
internal sealed class PluginDownloadClient : PluginProxy, IDownloadClient
{
    private readonly IDownloadClient _inner;

    public PluginDownloadClient(LoadedPlugin plugin, IDownloadClient inner, ILogger logger) : base(plugin, inner.Name, inner.DisplayName, logger)
    {
        _inner = inner;
        // Copied, so the plugin can't change it after it was checked.
        var descriptor = inner.Descriptor;
        Descriptor = descriptor with { Fields = descriptor.Fields.Select(f => f with { Options = f.Options?.ToList() }).ToList() };
        if (PluginFields.DeclarationProblem(Descriptor.Fields) is { } problem) throw new PluginLoadException($"The download client '{Name}' can't be used: {problem}.");
    }

    public DownloadClientDescriptor Descriptor { get; }

    public string? Problem(PluginValues settings) => Ask(() => _inner.Problem(settings), "settings check");

    public string? Scope(PluginValues settings) => Ask(() => _inner.Scope(settings), "description");

    public Task<DownloadClientTestResult> TestAsync(PluginValues settings, CancellationToken ct = default) => CallAsync(() => _inner.TestAsync(settings, ct), ct);

    public Task<IReadOnlyList<ClientDownload>> ListAsync(PluginValues settings, CancellationToken ct = default) => ListAsync(() => _inner.ListAsync(settings, ct), ct);

    public Task<string?> AddAsync(PluginValues settings, NewDownload download, CancellationToken ct = default) => CallAsync(() => _inner.AddAsync(settings, download, ct), ct);

    public Task PauseAsync(PluginValues settings, string id, CancellationToken ct = default) => DoAsync(() => _inner.PauseAsync(settings, id, ct), ct);

    public Task ResumeAsync(PluginValues settings, string id, CancellationToken ct = default) => DoAsync(() => _inner.ResumeAsync(settings, id, ct), ct);

    public Task RemoveAsync(PluginValues settings, string id, bool deleteData, CancellationToken ct = default) =>
        DoAsync(() => _inner.RemoveAsync(settings, id, deleteData, ct), ct);

    public Task<IReadOnlyList<ClientFile>> FilesAsync(PluginValues settings, string id, CancellationToken ct = default) =>
        ListAsync(() => _inner.FilesAsync(settings, id, ct), ct);

    public Task<TorrentDetails?> DetailsAsync(PluginValues settings, string id, TorrentStatus status, CancellationToken ct = default) =>
        CallAsync(() => _inner.DetailsAsync(settings, id, status, ct), ct);

    /// <summary>Copies the answer, so that a list of the plugin's own isn't read after the call.</summary>
    private Task<IReadOnlyList<T>> ListAsync<T>(Func<Task<IReadOnlyList<T>>> call, CancellationToken ct) =>
        CallAsync<IReadOnlyList<T>>(async () => (await call()).ToList(), ct);

    private Task DoAsync(Func<Task> call, CancellationToken ct) =>
        CallAsync(async () =>
        {
            await call();
            return true;
        }, ct);

    protected override Exception Failure(string message) => new DownloadClientException(message);

    protected override bool IsFailure(Exception ex) => ex is DownloadClientException;
}
