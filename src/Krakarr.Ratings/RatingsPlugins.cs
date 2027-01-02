using Krakarr.Core.Configuration;
using Krakarr.Core.Health;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Ratings;

/// <summary>Ratings plugins an admin unloaded, by id.</summary>
public sealed record RatingsPluginSettings : IPluginSettings
{
    public static string SectionKey => "ratings.plugins";

    public List<string> Unloaded { get; init; } = [];
}

/// <summary>The providers of ratings (see <see cref="PluginHost{TProvider, TSettings}"/>).</summary>
public sealed class RatingsPlugins(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger<RatingsPlugins> logger)
    : PluginHost<IRatingsProvider, RatingsPluginSettings>(paths, scopes, services, logger)
{
    public override string Kind => "ratings";
    public override string Label => "ratings";
    public override string SettingsLink => "/settings/metadata";

    public override async Task<bool> InUseAsync(ISettingsService settings, CancellationToken ct = default) =>
        (await settings.GetAsync<MetadataSettings>(ct)).RatingsProvider.Length > 0;

    protected override string NameOf(IRatingsProvider provider) => provider.Name;

    protected override PluginProxy Wrap(LoadedPlugin plugin, IRatingsProvider provider) => new PluginRatings(plugin, provider, logger);
}

/// <summary>A plugin's provider as the rest of Krakarr sees it.</summary>
internal sealed class PluginRatings(LoadedPlugin plugin, IRatingsProvider inner, ILogger logger) : PluginProviderProxy(plugin, inner, logger), IRatingsProvider
{
    public Task<RatingsLookup> LookupAsync(PluginValues settings, string imdbId, CancellationToken ct = default) =>
        QueryAsync(settings, () => inner.LookupAsync(settings, imdbId, ct), ct);
}

/// <summary>The providers of ratings there are, and the rules for their settings. Only one is used at a time, as titles have one set of scores.</summary>
public class RatingsDirectory(RatingsPlugins? plugins) : OptionalPluginChoice<IRatingsProvider>
{
    /// <summary>Overridable so tests can use providers that aren't plugins.</summary>
    public override IReadOnlyList<IRatingsProvider> Providers => plugins?.Providers ?? [];

    protected override string Label => "ratings provider";
}

/// <summary>Ratings are on, but their provider's plugin isn't loaded.</summary>
public sealed class RatingsHealthCheck(ISettingsService settings, RatingsDirectory providers) : IHealthCheck
{
    public string Id => "ratings";
    public string Name => "Ratings";

    public async Task<IReadOnlyList<HealthProblem>> CheckAsync(CancellationToken ct = default)
    {
        var selected = (await settings.GetAsync<MetadataSettings>(ct)).RatingsProvider;
        if (selected.Length == 0 || providers.Find(selected) is not null) return [];
        return [new HealthProblem(selected, HealthSeverity.Warning,
            $"The plugin of the ratings provider '{selected}' isn't loaded, so scores are no longer updated. Those you have stay.", "/settings/metadata")];
    }
}
