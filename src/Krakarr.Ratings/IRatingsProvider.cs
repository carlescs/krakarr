using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;

namespace Krakarr.Ratings;

public enum RatingsOutcome
{
    Found,
    /// <summary>The service has no such title: a definite answer, which removes the scores that are stored.</summary>
    NotFound,
    /// <summary>The service refused the key (invalid, or its quota is used up); more requests today are pointless.</summary>
    Refused,
}

public readonly record struct RatingsLookup(RatingsOutcome Outcome, RatingsInfo? Info = null);

/// <summary>
/// Knows the scores of movies and series. Plugins implement it; one instance serves all calls. A provider only asks its service:
/// which titles are looked up and when, the daily limit, caching and storing are Krakarr's.
/// </summary>
public interface IRatingsProvider : IPluginProvider
{
    /// <summary>The scores and facts of a title.</summary>
    /// <param name="imdbId">A valid IMDb id of a title ("tt0133093").</param>
    /// <exception cref="MetadataException">
    /// The service can't be reached or answered with something unexpected; worth trying again later. The message is for the log.
    /// </exception>
    Task<RatingsLookup> LookupAsync(PluginValues settings, string imdbId, CancellationToken ct = default);
}
