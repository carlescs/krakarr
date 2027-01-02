using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;
using Krakarr.Plugins;

namespace Krakarr.Series;

/// <summary>The sources of series metadata there are besides TMDB, and the rules for their settings.</summary>
public class SeriesSourceDirectory(SeriesSourcePlugins? plugins) : PluginChoice<ISeriesMetadataSource>
{
    /// <summary>Overridable so tests can use sources that aren't plugins.</summary>
    public override IReadOnlyList<ISeriesMetadataSource> Providers => plugins?.Providers ?? [];

    protected override PluginOption Default { get; } = new(MetadataSettings.Tmdb, "TMDB", null, true, true, []);

    protected override string Label => "series metadata source";

    protected override PluginOption Describe(ISeriesMetadataSource provider) =>
        new(provider.Name, provider.DisplayName, provider.Descriptor.Hint, true, false, provider.Descriptor.Fields);

    protected override string? ProblemOf(ISeriesMetadataSource provider, PluginValues settings) => provider.Problem(settings);

    public static SeriesSourceConnection Connection(ISeriesMetadataSource source, MetadataSettings settings) =>
        new(settings.SeriesSources.GetValueOrDefault(source.Name) ?? [], settings.Language);
}
