using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;

namespace Krakarr.Series;

/// <summary>A source to choose in the settings.</summary>
/// <param name="Available">False while its plugin isn't loaded.</param>
public sealed record SeriesSourceDto(string Name, string DisplayName, string? Hint, bool Available, IReadOnlyList<PluginField> Fields);

/// <summary>
/// The sources of series metadata there are besides TMDB, and the rules for their settings. They come and go with their plugins, so look
/// them up each time.
/// </summary>
public class SeriesSourceDirectory(SeriesSourcePlugins? plugins)
{
    /// <summary>Overridable so tests can use sources that aren't plugins.</summary>
    public virtual IReadOnlyList<ISeriesMetadataSource> Sources => plugins?.Providers ?? [];

    /// <summary>The source with this name; null while its plugin isn't loaded.</summary>
    public ISeriesMetadataSource? Find(string name) => Sources.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    public static SeriesSourceConnection Connection(ISeriesMetadataSource source, MetadataSettings settings) =>
        new(settings.SeriesSources.GetValueOrDefault(source.Name) ?? [], settings.Language);

    /// <summary>TMDB, the loaded sources, and the selected one when it isn't loaded.</summary>
    public IReadOnlyList<SeriesSourceDto> List(MetadataSettings settings)
    {
        List<SeriesSourceDto> list = [new(MetadataSettings.Tmdb, "TMDB", null, true, [])];
        list.AddRange(Sources.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).Select(s => new SeriesSourceDto(s.Name, s.DisplayName, s.Descriptor.Hint, true, s.Descriptor.Fields)));
        if (!list.Exists(s => s.Name == settings.SeriesSource)) list.Add(new(settings.SeriesSource, settings.SeriesSource, null, false, []));
        return list;
    }

    /// <summary>Why <paramref name="source"/> can't be used with these settings, or null.</summary>
    public static string? Problem(ISeriesMetadataSource source, PluginValues settings)
    {
        var fields = source.Descriptor.Fields;
        if (PluginFields.Problem(fields, settings) is { } problem) return problem;
        var missing = fields.FirstOrDefault(f => f.Required && !settings.Has(f.Key));
        return missing is null ? source.Problem(settings) : $"{source.DisplayName} needs: {missing.Label}";
    }

    /// <summary>A copy for the API, without secrets.</summary>
    public MetadataSettings Hide(MetadataSettings settings) => settings.Masked() with
    {
        SeriesSources = settings.SeriesSources.ToDictionary(s => s.Key, s => PluginFields.Hide(Find(s.Key)?.Descriptor.Fields, s.Value) ?? []),
    };

    /// <summary>
    /// The settings to use: <paramref name="incoming"/>, with masked secrets filled in from <paramref name="stored"/>. What was entered
    /// for a source whose plugin isn't loaded stays as it is.
    /// </summary>
    public MetadataSettings Restore(MetadataSettings incoming, MetadataSettings stored)
    {
        var selected = string.IsNullOrWhiteSpace(incoming.SeriesSource) ? MetadataSettings.Tmdb : incoming.SeriesSource.Trim().ToLowerInvariant();
        var sources = stored.SeriesSources.Where(s => Find(s.Key) is null).ToDictionary();
        foreach (var (key, values) in incoming.SeriesSources ?? [])
        {
            if (Find(key) is { } source)
                sources[source.Name] = PluginFields.Restore(source.Descriptor.Fields, values, stored.SeriesSources.GetValueOrDefault(source.Name)) ?? [];
        }

        // Also for a source that asks for nothing: it can stay selected while its plugin isn't loaded.
        if (Find(selected) is { } chosen) sources.TryAdd(chosen.Name, []);
        return incoming.WithSecretsFrom(stored) with { SeriesSource = selected, SeriesSources = sources };
    }

    /// <summary>Why the result of <see cref="Restore"/> can't be saved, or null. Only the selected source has to be set up completely.</summary>
    public string? Problem(MetadataSettings settings)
    {
        foreach (var (name, values) in settings.SeriesSources)
        {
            if (Find(name) is { } source && PluginFields.Problem(source.Descriptor.Fields, values) is { } problem) return $"{source.DisplayName}: {problem}";
        }

        if (settings.SeriesSource == MetadataSettings.Tmdb) return null;
        if (Find(settings.SeriesSource) is { } selected) return Problem(selected, settings.SeriesSources.GetValueOrDefault(selected.Name) ?? []);

        // Other settings can still be saved while the plugin of the selected source isn't loaded.
        return settings.SeriesSources.ContainsKey(settings.SeriesSource) ? null : $"There is no series metadata source '{settings.SeriesSource}' to choose";
    }
}
