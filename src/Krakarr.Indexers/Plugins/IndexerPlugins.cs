using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Indexers.Plugins;

/// <summary>Indexer plugins an admin unloaded, by id.</summary>
public sealed record IndexerPluginSettings : IPluginSettings
{
    public static string SectionKey => "indexers.plugins";

    public List<string> Unloaded { get; init; } = [];
}

/// <summary>The types of indexer, which all come from plugins (see <see cref="PluginHost{TProvider, TSettings}"/>).</summary>
public sealed class IndexerPlugins(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger<IndexerPlugins> logger)
    : PluginHost<IIndexerClient, IndexerPluginSettings>(paths, scopes, services, logger)
{
    public override string Kind => "indexers";
    public override string Label => "indexer";
    public override string SettingsLink => "/indexers";

    protected override string NameOf(IIndexerClient provider) => provider.Name;

    protected override PluginProxy Wrap(LoadedPlugin plugin, IIndexerClient provider) => new PluginIndexerClient(plugin, provider, logger);
}

/// <summary>A plugin's type of indexer as the rest of Krakarr sees it.</summary>
internal sealed class PluginIndexerClient : PluginProxy, IIndexerClient
{
    private const int ShortestSecret = 4;

    private readonly IIndexerClient _inner;

    public PluginIndexerClient(LoadedPlugin plugin, IIndexerClient inner, ILogger logger) : base(plugin, inner.Name, inner.DisplayName, logger)
    {
        _inner = inner;
        // Copied, so the plugin can't change it after it was checked.
        var descriptor = inner.Descriptor;
        Descriptor = descriptor with { Fields = descriptor.Fields.Select(f => f with { Options = f.Options?.ToList() }).ToList() };
        if (PluginFields.DeclarationProblem(Descriptor.Fields) is { } problem) throw new PluginLoadException($"The indexer type '{Name}' can't be used: {problem}.");
    }

    public IndexerDescriptor Descriptor { get; }

    public string? Problem(PluginValues settings) => Ask(() => _inner.Problem(settings), "settings check");

    public Task<IndexerCapabilities> GetCapabilitiesAsync(IndexerConnection indexer, bool refresh = false, CancellationToken ct = default) =>
        QueryAsync(indexer, async () =>
        {
            var caps = await _inner.GetCapabilitiesAsync(indexer, refresh, ct);
            return caps with
            {
                MovieSearchParams = caps.MovieSearchParams.ToHashSet(),
                TvSearchParams = caps.TvSearchParams.ToHashSet(),
                Categories = caps.Categories.ToList(),
            };
        }, ct);

    public Task<IReadOnlyList<ReleaseInfo>> SearchAsync(IndexerConnection indexer, SearchCriteria criteria, CancellationToken ct = default) =>
        QueryAsync<IReadOnlyList<ReleaseInfo>>(indexer, async () => (await _inner.SearchAsync(indexer, criteria, ct))
            .Where(r => !string.IsNullOrWhiteSpace(r.Title) && !string.IsNullOrEmpty(r.Guid))
            .Select(r => r with { Categories = r.Categories.ToList(), Languages = r.Languages.ToList(), LinkToken = null })
            .ToList(), ct);

    /// <summary>Messages end up in responses, Health and the search log, so what the plugin says never shows the indexer's keys.</summary>
    private async Task<T> QueryAsync<T>(IndexerConnection indexer, Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await CallAsync(call, ct);
        }
        catch (IndexerException ex) when (WithoutSecrets(ex.Message, indexer.Settings) is var message && message != ex.Message)
        {
            throw new IndexerException(message);
        }
    }

    private string WithoutSecrets(string message, PluginValues settings)
    {
        foreach (var field in Descriptor.Fields.Where(f => f.Type == PluginFieldType.Secret))
        {
            if (settings.Text(field.Key) is not { Length: >= ShortestSecret } secret) continue;
            message = message.Replace(secret, Secrets.Mask, StringComparison.Ordinal).Replace(Uri.EscapeDataString(secret), Secrets.Mask, StringComparison.Ordinal);
        }

        return message;
    }

    protected override Exception Failure(string message) => new IndexerException(message);

    protected override bool IsFailure(Exception ex) => ex is IndexerException;
}
