using Krakarr.Indexers;

namespace Krakarr.Host.Tests;

/// <summary>Types of indexer that aren't plugins.</summary>
internal sealed class FakeIndexerTypes(params IIndexerClient[] types) : IndexerDirectory(null)
{
    public override IReadOnlyList<IIndexerClient> Types => types;
}
