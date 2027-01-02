using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;

namespace Krakarr.Indexers.Tests;

internal static class Values
{
    public static PluginValues Of(params (string Key, string Value)[] values) =>
        new(values.Select(v => KeyValuePair.Create(v.Key, JsonSerializer.SerializeToElement(v.Value))));
}

/// <summary>Types as if their plugins were loaded; <see cref="Loaded"/> can change like plugins come and go.</summary>
internal sealed class FakeTypes(params IIndexerClient[] types) : IndexerDirectory(null)
{
    public List<IIndexerClient> Loaded { get; } = [.. types];

    public override IReadOnlyList<IIndexerClient> Types => Loaded;
}

/// <summary>A type whose answers the test decides.</summary>
internal sealed class FakeType(string name, Func<IndexerConnection, Task<IReadOnlyList<ReleaseInfo>>> search) : IIndexerClient
{
    public List<IndexerConnection> Searched { get; } = [];

    public string Name => name;
    public string DisplayName => name.ToUpperInvariant();
    public IndexerDescriptor Descriptor => new([]);

    public Task<IReadOnlyList<ReleaseInfo>> SearchAsync(IndexerConnection indexer, SearchCriteria criteria, CancellationToken ct = default)
    {
        lock (Searched) Searched.Add(indexer);
        return search(indexer);
    }

    public Task<IndexerCapabilities> GetCapabilitiesAsync(IndexerConnection indexer, bool refresh = false, CancellationToken ct = default) =>
        throw new NotSupportedException();
}
