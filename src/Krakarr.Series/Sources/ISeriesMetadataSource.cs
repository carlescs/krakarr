using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;

namespace Krakarr.Series;

/// <summary>The id a source looks shows up by. Krakarr knows every series by these two and no others.</summary>
public enum SeriesIdKind
{
    Tmdb,
    Tvdb,
}

/// <param name="Fields">The settings a source asks for.</param>
/// <param name="Id">The id it finds a show by. Krakarr looks up the one a series lacks through TMDB.</param>
/// <param name="TvdbOrder">Its seasons and episodes are numbered as on TheTVDB, which is what scene numbering maps.</param>
public sealed record SeriesSourceDescriptor(IReadOnlyList<PluginField> Fields, SeriesIdKind Id, bool TvdbOrder = false, string? Hint = null);

/// <param name="Settings">What was entered for the source's fields.</param>
/// <param name="Language">The metadata language, as a culture name ("en-US").</param>
public sealed record SeriesSourceConnection(PluginValues Settings, string Language);

/// <summary>
/// Where series, seasons and episodes come from. Plugins implement it; TMDB, whose client movies need anyway, is built in. One
/// instance serves all calls. A source only asks its service: which series to refresh, what happens to the episodes, alternate titles
/// and scene numbering are Krakarr's.
/// </summary>
/// <remarks>
/// Every call throws a <see cref="MetadataException"/> with a message for the user when it fails (with the HTTP status, so a rejected
/// key is recognised) and never answers with half a show: episodes that are missing from an answer are removed from the library.
/// </remarks>
public interface ISeriesMetadataSource
{
    /// <summary>Identifies the source in settings: lowercase letters and digits.</summary>
    string Name { get; }
    string DisplayName { get; }
    SeriesSourceDescriptor Descriptor { get; }

    /// <summary>Why these settings can't work, beyond what the fields already say; null when they can.</summary>
    string? Problem(PluginValues settings) => null;

    /// <summary>Checks that the service can be reached and accepts the settings, e.g. by signing in.</summary>
    Task TestAsync(SeriesSourceConnection connection, CancellationToken ct = default);

    /// <summary>Shows by name, each with at least the id of <see cref="SeriesSourceDescriptor.Id"/>.</summary>
    Task<IReadOnlyList<SeriesLookup>> SearchAsync(SeriesSourceConnection connection, string query, CancellationToken ct = default);

    /// <summary>The show with all its episodes. <see cref="SeriesSourceTools"/> helps with statuses and absolute numbers.</summary>
    /// <param name="id">Of the kind <see cref="SeriesSourceDescriptor.Id"/> says.</param>
    Task<SeriesInfo> GetSeriesAsync(SeriesSourceConnection connection, int id, CancellationToken ct = default);
}

/// <summary>What sources need to turn their service's answers into Krakarr's.</summary>
public static class SeriesSourceTools
{
    /// <summary>The HTTP client for requests to a source's service. It has no base address.</summary>
    public const string HttpClientName = "seriesmetadata";

    /// <summary>
    /// TMDB statuses: Returning Series, In Production, Planned, Pilot, Ended, Canceled (TheTVDB: Continuing, Ended, Upcoming).
    /// </summary>
    public static string NormalizeStatus(string? status) => status?.ToLowerInvariant() switch
    {
        "ended" or "canceled" or "cancelled" => "Ended",
        "planned" or "in production" or "pilot" or "upcoming" => "Upcoming",
        _ => "Continuing",
    };

    /// <summary>
    /// For shows without absolute numbers: counts the regular episodes in season and episode order (specials get none). The
    /// episodes come back in that order.
    /// </summary>
    public static List<EpisodeInfo> WithAbsoluteNumbers(IEnumerable<EpisodeInfo> episodes)
    {
        var absolute = 0;
        return episodes
            .OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber)
            .Select(e => e.SeasonNumber > 0 ? e with { AbsoluteNumber = ++absolute } : e)
            .ToList();
    }
}
