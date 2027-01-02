using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;

namespace Krakarr.Series;

/// <summary>Where scene releases put a TheTVDB episode: TheTVDB numbers on the left, scene numbers on the right.</summary>
public sealed record SceneMapping(int Season, int Episode, int SceneSeason, int SceneEpisode);

/// <summary>
/// Knows the names and numbers scene releases use for series. Plugins implement it; one instance serves all calls. When a series is
/// asked about and what the answer does to its episodes is Krakarr's.
/// </summary>
/// <remarks>
/// A call throws a <see cref="MetadataException"/> with a message for the user when it fails, which leaves what is stored as it is. An
/// empty answer means that there is nothing for the series, and removes it.
/// </remarks>
public interface ISceneMappingProvider : IPluginProvider
{
    /// <summary>The series' scene numbering; empty when there is none.</summary>
    Task<IReadOnlyList<SceneMapping>> GetMappingsAsync(PluginValues settings, int tvdbId, CancellationToken ct = default);

    /// <summary>Names scene releases use for the series; empty when there are none.</summary>
    Task<IReadOnlyList<string>> GetNamesAsync(PluginValues settings, int tvdbId, CancellationToken ct = default);
}

/// <summary>What providers share with Krakarr.</summary>
public static class SceneMappingHttp
{
    /// <summary>The HTTP client for requests to a provider's service. It has no base address.</summary>
    public const string ClientName = "scenemapping";
}
