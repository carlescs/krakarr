using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Series;

/// <summary>Scene mapping plugins an admin unloaded, by id.</summary>
public sealed record SceneMappingPluginSettings : IPluginSettings
{
    public static string SectionKey => "scenemapping.plugins";

    public List<string> Unloaded { get; init; } = [];
}

/// <summary>The providers of scene mappings (see <see cref="PluginHost{TProvider, TSettings}"/>).</summary>
public sealed class SceneMappingPlugins(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger<SceneMappingPlugins> logger)
    : PluginHost<ISceneMappingProvider, SceneMappingPluginSettings>(paths, scopes, services, logger)
{
    public override string Kind => "scenemapping";
    public override string Label => "scene mapping";
    public override string SettingsLink => "/settings/metadata";

    public override async Task<bool> InUseAsync(ISettingsService settings, CancellationToken ct = default) =>
        (await settings.GetAsync<MetadataSettings>(ct)).SceneMappingProvider.Length > 0;

    protected override string NameOf(ISceneMappingProvider provider) => provider.Name;

    protected override PluginProxy Wrap(LoadedPlugin plugin, ISceneMappingProvider provider) => new PluginSceneMapping(plugin, provider, logger);
}

/// <summary>A plugin's provider as the rest of Krakarr sees it.</summary>
internal sealed class PluginSceneMapping(LoadedPlugin plugin, ISceneMappingProvider inner, ILogger logger)
    : PluginProviderProxy(plugin, inner, logger), ISceneMappingProvider
{
    public Task<IReadOnlyList<SceneMapping>> GetMappingsAsync(PluginValues settings, int tvdbId, CancellationToken ct = default) =>
        QueryAsync<IReadOnlyList<SceneMapping>>(settings, async () => (await inner.GetMappingsAsync(settings, tvdbId, ct)).ToList(), ct);

    public Task<IReadOnlyList<string>> GetNamesAsync(PluginValues settings, int tvdbId, CancellationToken ct = default) =>
        QueryAsync<IReadOnlyList<string>>(settings, async () => (await inner.GetNamesAsync(settings, tvdbId, ct)).Where(n => !string.IsNullOrWhiteSpace(n)).ToList(), ct);
}

/// <summary>The providers of scene mappings there are, and the rules for their settings.</summary>
public class SceneMappingDirectory(SceneMappingPlugins? plugins) : OptionalPluginChoice<ISceneMappingProvider>
{
    /// <summary>Overridable so tests can use providers that aren't plugins.</summary>
    public override IReadOnlyList<ISceneMappingProvider> Providers => plugins?.Providers ?? [];

    protected override string Label => "scene mapping provider";
}
