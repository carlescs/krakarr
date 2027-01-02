using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Subtitles.Plugins;

/// <summary>Subtitle plugins an admin unloaded, by id.</summary>
public sealed record SubtitlePluginSettings : IPluginSettings
{
    public static string SectionKey => "subtitles.plugins";

    public List<string> Unloaded { get; init; } = [];
}

/// <summary>The subtitle providers, which all come from plugins (see <see cref="PluginHost{TProvider, TSettings}"/>).</summary>
public sealed class SubtitlePlugins(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger<SubtitlePlugins> logger)
    : PluginHost<ISubtitleProvider, SubtitlePluginSettings>(paths, scopes, services, logger)
{
    public override string Kind => "subtitles";
    public override string Label => "subtitle";
    public override string SettingsLink => "/settings/subtitles";

    /// <summary>Stored as the provider of subtitles that came from no provider.</summary>
    protected override IReadOnlyCollection<string> ReservedNames { get; } = [SubtitleUpgrade.DiskProvider, SubtitleEndpoints.EmbeddedProvider];

    public override async Task<bool> InUseAsync(ISettingsService settings, CancellationToken ct = default) =>
        (await settings.GetAsync<SubtitleSettings>(ct)).Enabled;

    /// <summary>The settings a provider declares besides its API key and account; null while it isn't loaded.</summary>
    public IReadOnlyList<PluginField>? ExtraFields(string provider) =>
        Providers.OfType<PluginSubtitleProvider>().FirstOrDefault(p => string.Equals(p.Name, provider, StringComparison.OrdinalIgnoreCase))?.ExtraFields;

    protected override string NameOf(ISubtitleProvider provider) => provider.Name;

    protected override PluginProxy Wrap(LoadedPlugin plugin, ISubtitleProvider provider) => new PluginSubtitleProvider(plugin, provider, logger);
}
