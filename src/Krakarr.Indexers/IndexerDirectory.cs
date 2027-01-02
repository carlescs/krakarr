using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Indexers.Plugins;

namespace Krakarr.Indexers;

/// <summary>The types of indexer there are right now. They come and go with their plugins, so look them up each time.</summary>
public class IndexerDirectory(IndexerPlugins? plugins)
{
    /// <summary>Overridable so tests can use types that aren't plugins.</summary>
    public virtual IReadOnlyList<IIndexerClient> Types => plugins?.Providers ?? [];

    /// <summary>The type with this name; null while its plugin isn't loaded.</summary>
    public IIndexerClient? Find(string? name) => Types.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    public static IndexerConnection Connection(Indexer indexer) =>
        new(indexer.Id, indexer.Name, indexer.Settings, indexer.MovieCategories, indexer.TvCategories, indexer.DefaultLanguage);

    /// <summary>Why an indexer of this type can't be used with these settings, or null.</summary>
    public static string? Problem(IIndexerClient type, PluginValues settings)
    {
        var fields = type.Descriptor.Fields;
        if (PluginFields.Problem(fields, settings) is { } problem) return problem;
        var missing = fields.FirstOrDefault(f => f.Required && !settings.Has(f.Key));
        return missing is null ? type.Problem(settings) : $"{type.DisplayName} needs: {missing.Label}";
    }
}
