using Krakarr.Core.Plugins;

namespace Krakarr.MediaServers;

/// <summary>What a media server can do besides rescanning folders. Krakarr only calls what is listed here.</summary>
[Flags]
public enum MediaServerFeatures
{
    None = 0,
    /// <summary>Finds titles with what was watched of them, and lists what was played last.</summary>
    PlayStatus = 1,
    /// <summary>Play status is per account of the server, so Krakarr's users are linked to them. Without it there is one play status for everyone.</summary>
    Accounts = 2,
    /// <summary>Finds titles and links to their page (<see cref="IMediaServer.LinkTo"/>).</summary>
    Links = 4,
}

/// <param name="Fields">Settings it asks for. It is in use once every required one is filled in.</param>
/// <param name="Hint">What connecting it does, shown below its name.</param>
public sealed record MediaServerDescriptor(IReadOnlyList<PluginField> Fields, MediaServerFeatures Features = MediaServerFeatures.None, string? Hint = null);

public sealed record MediaServerTestResult(bool Success, string? ServerName = null, string? Version = null, string? Message = null);

/// <summary>Folders to rescan, or <see cref="Everything"/> when too many folders changed to list them.</summary>
public sealed record MediaServerRefreshBatch(IReadOnlyList<string> Folders, bool Everything);

public enum MediaServerTitleKind
{
    Movie,
    Series,
}

/// <summary>What Krakarr knows about a title, to find the same title on the server.</summary>
public sealed record MediaServerLookup(MediaServerTitleKind Kind, string Title, string? OriginalTitle, int Year, int? TmdbId, int? TvdbId, string? ImdbId)
{
    /// <summary>The titles to search for, in order.</summary>
    public IEnumerable<string> Terms =>
        new[] { Title, OriginalTitle }.OfType<string>().Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>An episode as Krakarr knows it, to find it among those of the server.</summary>
public sealed record MediaServerEpisodeLookup(int SeasonNumber, int EpisodeNumber, int? TmdbId, int? TvdbId);

/// <summary>How much of a movie or episode was watched. <see cref="Progress"/> (0–1) is set while it is part-way watched and not marked played.</summary>
public sealed record MediaServerPlay(bool Played, int PlayCount, double? Progress, DateTimeOffset? LastPlayed)
{
    /// <param name="position">Where it was stopped, in the unit of <paramref name="duration"/>.</param>
    public static MediaServerPlay From(bool played, int playCount, long position, long? duration, DateTimeOffset? lastPlayed) =>
        new(played, playCount, !played && position > 0 && duration is > 0 ? Math.Clamp((double)position / duration.Value, 0, 1) : null, lastPlayed);
}

/// <summary>A movie, series or episode on the server.</summary>
/// <param name="ProviderIds">Its ids by provider: "Tmdb", "Tvdb" and "Imdb", in any case.</param>
/// <param name="LastEpisodeNumber">The last episode of a file with several.</param>
/// <param name="ServerId">The server it is on, when a link needs it.</param>
public sealed record MediaServerItem(string Id, string? Name, int? Year = null, IReadOnlyDictionary<string, string?>? ProviderIds = null,
    int? SeasonNumber = null, int? EpisodeNumber = null, int? LastEpisodeNumber = null, MediaServerPlay? Play = null, string? ServerId = null);

/// <summary>
/// A movie or episode that was played. <see cref="ProviderIds"/> are the movie's or, for an episode, the series' ids, so it can be
/// matched with the library.
/// </summary>
public sealed record RecentPlay(MediaServerTitleKind Kind, IReadOnlyDictionary<string, string?> ProviderIds, int? SeasonNumber, int? EpisodeNumber, DateTimeOffset Played, bool Finished);

/// <summary>A user account on a media server.</summary>
public sealed record MediaServerUser(string Id, string? Name);

/// <summary>The server can't be reached or refused a request; the message says why, and is shown to admins.</summary>
public sealed class MediaServerException(string message) : Exception(message);

/// <summary>
/// A kind of media server Krakarr can work with. Plugins implement it, mostly through <see cref="HttpMediaServer"/>; one instance
/// serves all calls. It only talks to the server: what to refresh, whose play status to read and matching with the library is up
/// to Krakarr. Throw a <see cref="MediaServerException"/> when a call fails. Changing this breaks existing plugins, so new
/// members need a default.
/// </summary>
public interface IMediaServer
{
    /// <summary>Identifies it in settings and for the accounts of users: lowercase letters, digits, '-' and '_'.</summary>
    string Name { get; }
    string DisplayName { get; }
    MediaServerDescriptor Descriptor { get; }

    /// <summary>What is wrong with the settings beyond what their fields already say, or null.</summary>
    string? Problem(PluginValues settings) => null;

    /// <summary>Connects with settings that may not be saved yet.</summary>
    Task<MediaServerTestResult> TestAsync(PluginValues settings, CancellationToken ct = default);

    /// <summary>Has the server rescan folders, given as it sees them.</summary>
    Task RefreshAsync(PluginValues settings, MediaServerRefreshBatch batch, CancellationToken ct = default);

    /// <summary>The title, or null when the server doesn't have it; <see cref="MediaServerMatching.Match"/> picks it from search results.</summary>
    /// <param name="account">Whose play status to include; null for none, or without <see cref="MediaServerFeatures.Accounts"/>.</param>
    Task<MediaServerItem?> FindAsync(PluginValues settings, MediaServerLookup lookup, string? account, CancellationToken ct = default) => Task.FromResult<MediaServerItem?>(null);

    /// <summary>The episodes of a series from <see cref="FindAsync"/>: all of them, or those of a season.</summary>
    Task<IReadOnlyList<MediaServerItem>> EpisodesAsync(PluginValues settings, MediaServerItem series, int? season, string? account, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MediaServerItem>>([]);

    /// <summary>What was played last, newest first.</summary>
    Task<IReadOnlyList<RecentPlay>> RecentlyPlayedAsync(PluginValues settings, string? account, int limit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RecentPlay>>([]);

    /// <summary>The server's accounts, by name.</summary>
    Task<IReadOnlyList<MediaServerUser>> AccountsAsync(PluginValues settings, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MediaServerUser>>([]);

    /// <summary>The page a browser opens for an item.</summary>
    string? LinkTo(PluginValues settings, MediaServerItem item) => null;
}
