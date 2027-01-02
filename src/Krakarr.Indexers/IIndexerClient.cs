using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;

namespace Krakarr.Indexers;

/// <summary>An indexer can't be searched; the message says why and is shown to the user.</summary>
public sealed class IndexerException(string message, Exception? inner = null) : Exception(message, inner);

/// <param name="Fields">What the indexer's form asks for. An address that holds a key or passkey is a <see cref="PluginFieldType.Secret"/>.</param>
/// <param name="Hint">Shown under the type, e.g. what it is for.</param>
public sealed record IndexerDescriptor(IReadOnlyList<PluginField> Fields, string? Hint = null);

/// <summary>An indexer as its type sees it. Krakarr adds the rest (priority, seeders, seeding limits) to what it finds.</summary>
/// <param name="Id">0 while the indexer isn't saved.</param>
/// <param name="Settings">What was entered for the type's <see cref="IndexerDescriptor.Fields"/>.</param>
/// <param name="MovieCategories">Torznab categories to search movies in (2000–2999).</param>
/// <param name="TvCategories">Torznab categories to search series in (5000–5999).</param>
/// <param name="DefaultLanguage">Language of releases that name none, as a <see cref="MediaLanguages"/> code; null = English.</param>
public sealed record IndexerConnection(
    int Id, string Name, PluginValues Settings, IReadOnlyList<int> MovieCategories, IReadOnlyList<int> TvCategories, string? DefaultLanguage = null);

/// <summary>A category of an indexer, numbered as in Torznab; <paramref name="ParentId"/> is set for subcategories.</summary>
public sealed record IndexerCategory(int Id, string Name, int? ParentId = null);

/// <summary>What an indexer can be asked. The parameters are named as in Torznab ("q", "imdbid", "season"…).</summary>
public sealed record IndexerCapabilities
{
    public bool SearchAvailable { get; init; } = true;
    public bool MovieSearchAvailable { get; init; }
    public IReadOnlySet<string> MovieSearchParams { get; init; } = new HashSet<string>();
    public bool TvSearchAvailable { get; init; }
    public IReadOnlySet<string> TvSearchParams { get; init; } = new HashSet<string>();
    public IReadOnlyList<IndexerCategory> Categories { get; init; } = [];
}

/// <summary>
/// A type of indexer (Torznab, a tracker with an API of its own…); the indexers admins add use it by name. One instance searches
/// every indexer of its type and serves all calls. Plugins compile against this, so changing it breaks existing ones.
/// <para>It only talks to the indexer: Krakarr skips indexers that keep failing, merges and scores the releases, and keeps their
/// links out of responses. Send requests through <see cref="IndexerRequests"/>, so that keys don't follow a redirect.</para>
/// <para>Krakarr downloads a release's torrent file itself, without cookies or a login, so its link has to work on its own (with a
/// key or passkey in it), or the release needs a magnet link or info hash.</para>
/// </summary>
public interface IIndexerClient
{
    /// <summary>Stored with each indexer, so it never changes: up to 32 lowercase letters, digits, '-' and '_'.</summary>
    string Name { get; }

    string DisplayName { get; }

    IndexerDescriptor Descriptor { get; }

    /// <summary>
    /// Why these settings can't be used, as a sentence for the form, or null. Required fields are filled in, and every value fits its
    /// field's type.
    /// </summary>
    string? Problem(PluginValues settings) => null;

    /// <summary>What the indexer can be asked and its categories. Testing an indexer asks for this, and then for its latest releases.</summary>
    /// <param name="refresh">Ask the indexer, even if the answer is still remembered.</param>
    /// <exception cref="IndexerException">It can't be reached or refuses the settings.</exception>
    Task<IndexerCapabilities> GetCapabilitiesAsync(IndexerConnection indexer, bool refresh = false, CancellationToken ct = default);

    /// <summary>The releases that match, or the latest ones (<see cref="SearchCriteria.Rss"/>). Krakarr fills in whose they are.</summary>
    /// <exception cref="IndexerException">It can't be reached or refuses the settings.</exception>
    Task<IReadOnlyList<ReleaseInfo>> SearchAsync(IndexerConnection indexer, SearchCriteria criteria, CancellationToken ct = default);
}
