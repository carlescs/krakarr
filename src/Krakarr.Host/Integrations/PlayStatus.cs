using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.MediaServers;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Integrations;

/// <summary>
/// A movie's or episode's play state on one media server. <see cref="Progress"/> (0–1) is set while it is part-way
/// watched and not marked played.
/// </summary>
public sealed record PlayState(string Server, bool Played, int PlayCount, double? Progress, DateTimeOffset? LastPlayed)
{
    /// <summary>The play state of a matched item, or an unplayed one when the server sent none.</summary>
    public static PlayState From(string server, MediaServerItem item) => item.Play is { } play
        ? new(server, play.Played, play.PlayCount, play.Progress, play.LastPlayed)
        : new(server, false, 0, null, null);
}

/// <summary>An episode that is watched or part-way watched on a server (unwatched ones are left out to keep the list short).</summary>
public sealed record EpisodePlayState(int EpisodeId, bool Played, double? Progress, DateTimeOffset? LastPlayed);

/// <summary>
/// A series' play state on one server: of the <see cref="Total"/> downloaded episodes the server has, <see cref="Watched"/>
/// are played. <see cref="Episodes"/> lists the played and part-way watched ones.
/// </summary>
public sealed record SeriesPlayStatus(string Server, int Watched, int Total, List<EpisodePlayState> Episodes);

/// <summary>
/// A library title played on a media server. For a series, <see cref="SeasonNumber"/> and <see cref="EpisodeNumber"/>
/// are the last episode played. <see cref="Finished"/> is false while it was only played part-way.
/// </summary>
public sealed record RecentlyPlayedItem(MediaType MediaType, int Id, string Title, int Year, string? PosterUrl, DateTimeOffset Date,
    string Server, int? SeasonNumber, int? EpisodeNumber, bool Finished);

/// <summary>What was played last; <see cref="Enabled"/> is false when no media server is set up to report it.</summary>
public sealed record RecentlyPlayed(bool Enabled, IReadOnlyList<RecentlyPlayedItem> Items);

/// <summary>
/// Reads watched state and progress from the media servers set up for it, for the Krakarr user asking. On a server with
/// accounts that is the one linked to the user (<see cref="User.MediaServerAccounts"/>), else the one with the same name, else
/// <see cref="MediaServerConnection.DefaultAccount"/>. Servers are asked in parallel; one that fails or doesn't have the title
/// is just left out.
/// </summary>
public sealed class PlayStatusService(KrakarrDbContext db, MediaServerDirectory servers, MediaServerAccounts accounts, ILogger<PlayStatusService> logger)
{
    /// <summary>Plays read from each server: room for a few episodes of the same show before it fills the list.</summary>
    internal const int RecentPlaysPerServer = 60;

    /// <param name="Account">Whose play status is read; null on a server without accounts.</param>
    private sealed record Source(IMediaServer Server, PluginValues Settings, string? Account)
    {
        public string Name => Server.DisplayName;
    }

    /// <summary>
    /// The library titles played last on any server set up to report play status, newest first and one entry per title
    /// (a series shows its latest episode). Plays of titles not in the library are left out.
    /// </summary>
    private async Task<List<Title>> PlayedMoviesAsync(List<(string Server, RecentPlay Play)> plays, CancellationToken ct)
    {
        var tmdb = Ids(plays, MediaServerTitleKind.Movie, "Tmdb").Select(ParseInt).OfType<int>().ToList();
        var imdb = Ids(plays, MediaServerTitleKind.Movie, "Imdb").ToList();
        if (tmdb.Count + imdb.Count == 0) return [];
        return await db.Movies.AsNoTracking()
            .Where(m => tmdb.Contains(m.TmdbId) || (m.ImdbId != null && imdb.Contains(m.ImdbId)))
            .Select(m => new Title(m.Id, m.Title, m.Year, m.PosterUrl, m.TmdbId, null, m.ImdbId))
            .ToListAsync(ct);
    }

    private async Task<List<Title>> PlayedShowsAsync(List<(string Server, RecentPlay Play)> plays, CancellationToken ct)
    {
        var tvdb = Ids(plays, MediaServerTitleKind.Series, "Tvdb").Select(ParseInt).OfType<int>().ToList();
        var tmdb = Ids(plays, MediaServerTitleKind.Series, "Tmdb").Select(ParseInt).OfType<int>().ToList();
        var imdb = Ids(plays, MediaServerTitleKind.Series, "Imdb").ToList();
        if (tvdb.Count + tmdb.Count + imdb.Count == 0) return [];
        return await db.Series.AsNoTracking()
            .Where(s => (s.TvdbId != null && tvdb.Contains(s.TvdbId.Value)) || (s.TmdbId != null && tmdb.Contains(s.TmdbId.Value))
                || (s.ImdbId != null && imdb.Contains(s.ImdbId)))
            .Select(s => new Title(s.Id, s.Title, s.Year, s.PosterUrl, s.TmdbId, s.TvdbId, s.ImdbId))
            .ToListAsync(ct);
    }

    public async Task<RecentlyPlayed> RecentlyPlayedAsync(int? userId, int limit, CancellationToken ct)
    {
        var sources = await SourcesAsync(userId, ct);
        if (sources.Count == 0) return new(false, []);

        var perServer = await Task.WhenAll(sources.Select(source => TryAsync(source.Name, "recently played", async token =>
            (await source.Server.RecentlyPlayedAsync(source.Settings, source.Account, RecentPlaysPerServer, token)).Select(p => (Server: source.Name, Play: p)).ToList(), ct)));
        var plays = perServer.OfType<List<(string Server, RecentPlay Play)>>().SelectMany(p => p).OrderByDescending(p => p.Play.Played).ToList();
        if (plays.Count == 0) return new(true, []);

        // Match by provider id: one query per kind, bounded by the plays read.
        var movies = await PlayedMoviesAsync(plays, ct);
        var shows = await PlayedShowsAsync(plays, ct);

        var result = new List<RecentlyPlayedItem>(limit);
        var seen = new HashSet<(MediaType, int)>();
        foreach (var (server, play) in plays)
        {
            var movie = play.Kind == MediaServerTitleKind.Movie;
            if ((movie ? Find(movies, play) : Find(shows, play)) is not { } title) continue;
            var type = movie ? MediaType.Movie : MediaType.Series;
            if (!seen.Add((type, title.Id))) continue;
            result.Add(new(type, title.Id, title.Name, title.Year, title.PosterUrl, play.Played, server, play.SeasonNumber, play.EpisodeNumber, play.Finished));
            if (result.Count >= limit) break;
        }
        return new(true, result);
    }

    private sealed record Title(int Id, string Name, int Year, string? PosterUrl, int? TmdbId, int? TvdbId, string? ImdbId);

    private static Title? Find(List<Title> titles, RecentPlay play) =>
        titles.FirstOrDefault(t => SameId(play, "Tvdb", t.TvdbId?.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        ?? titles.FirstOrDefault(t => SameId(play, "Tmdb", t.TmdbId?.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        ?? titles.FirstOrDefault(t => SameId(play, "Imdb", t.ImdbId));

    private static bool SameId(RecentPlay play, string provider, string? ours) =>
        !string.IsNullOrEmpty(ours) && MediaServerMatching.ProviderId(play.ProviderIds, provider) is { } theirs && string.Equals(theirs, ours, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Ids(List<(string Server, RecentPlay Play)> plays, MediaServerTitleKind kind, string provider) =>
        plays.Where(p => p.Play.Kind == kind).Select(p => MediaServerMatching.ProviderId(p.Play.ProviderIds, provider)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    private static int? ParseInt(string s) => int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>The movie's play state on each server that has it; null when the movie doesn't exist.</summary>
    public async Task<IReadOnlyList<PlayState>?> MovieAsync(int id, int? userId, CancellationToken ct)
    {
        var movie = await db.Movies.AsNoTracking().Where(m => m.Id == id)
            .Select(m => new { m.Title, m.OriginalTitle, m.Year, m.TmdbId, m.ImdbId, HasFile = m.MovieFileId != null })
            .FirstOrDefaultAsync(ct);
        if (movie is null) return null;
        if (!movie.HasFile) return [];
        var sources = await SourcesAsync(userId, ct);
        if (sources.Count == 0) return [];

        var lookup = new MediaServerLookup(MediaServerTitleKind.Movie, movie.Title, movie.OriginalTitle, movie.Year, movie.TmdbId, null, movie.ImdbId);
        var results = await Task.WhenAll(sources.Select(source => TryAsync(source.Name, lookup.Title, async token =>
            await source.Server.FindAsync(source.Settings, lookup, source.Account, token) is { } item ? PlayState.From(source.Name, item) : null, ct)));
        return results.OfType<PlayState>().ToList();
    }

    /// <summary>The series' play state on each server that has it; null when the series doesn't exist.</summary>
    public async Task<IReadOnlyList<SeriesPlayStatus>?> SeriesAsync(int id, int? userId, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().Where(s => s.Id == id)
            .Select(s => new { Title = s.MetadataTitle != "" ? s.MetadataTitle : s.Title, s.Year, s.TmdbId, s.TvdbId, s.ImdbId })
            .FirstOrDefaultAsync(ct);
        if (series is null) return null;
        var sources = await SourcesAsync(userId, ct);
        if (sources.Count == 0) return [];

        // Only downloaded episodes can have been watched from the library: slim rows, one series.
        var episodes = await db.Episodes.AsNoTracking().Where(e => e.SeriesId == id && e.EpisodeFileId != null)
            .Select(e => new { e.Id, e.SeasonNumber, e.EpisodeNumber, e.TmdbId, e.TvdbId })
            .ToListAsync(ct);
        if (episodes.Count == 0) return [];
        var lookups = episodes.Select(e => new MediaServerEpisodeLookup(e.SeasonNumber, e.EpisodeNumber, e.TmdbId, e.TvdbId)).ToList();
        var episodeIds = episodes.Select(e => e.Id).ToList();

        var lookup = new MediaServerLookup(MediaServerTitleKind.Series, series.Title, null, series.Year, series.TmdbId, series.TvdbId, series.ImdbId);
        var results = await Task.WhenAll(sources.Select(source => TryAsync(source.Name, lookup.Title, async token =>
        {
            if (await source.Server.FindAsync(source.Settings, lookup, source.Account, token) is not { } show) return null;
            var matches = MediaServerMatching.MatchEpisodes(await source.Server.EpisodesAsync(source.Settings, show, null, source.Account, token), lookups);
            return Summarize(source.Name, matches, episodeIds);
        }, ct)));
        return results.OfType<SeriesPlayStatus>().ToList();
    }

    /// <summary>One server's play state of a series, from its items matched to the downloaded episodes (same order).</summary>
    private static SeriesPlayStatus Summarize(string server, MediaServerItem?[] matches, List<int> episodeIds)
    {
        var states = new List<EpisodePlayState>();
        int total = 0, watched = 0;
        for (var i = 0; i < matches.Length; i++)
        {
            if (matches[i] is not { } item) continue;
            total++;
            var state = PlayState.From(server, item);
            if (state.Played) watched++;
            if (state.Played || state.Progress is not null)
                states.Add(new(episodeIds[i], state.Played, state.Progress, state.LastPlayed));
        }

        return new SeriesPlayStatus(server, watched, total, states);
    }

    /// <param name="userId">The Krakarr user asking; null (the API key) reads the default accounts.</param>
    private async Task<List<Source>> SourcesAsync(int? userId, CancellationToken ct)
    {
        var connected = (await servers.ConnectedAsync(ct)).Where(s => s.Connection.PlayStatus && s.Can(MediaServerFeatures.PlayStatus)).ToList();
        if (connected.Count == 0) return [];

        var user = userId is null ? null : await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new LinkedUser(u.Username, u.MediaServerAccounts))
            .FirstOrDefaultAsync(ct);
        var sources = new List<Source>();
        foreach (var server in connected)
        {
            var account = server.Can(MediaServerFeatures.Accounts) ? await AccountAsync(server, user, ct) : null;
            if (account is not null || !server.Can(MediaServerFeatures.Accounts)) sources.Add(new(server.Server, server.Connection.Settings, account));
        }

        return sources;
    }

    private sealed record LinkedUser(string Username, Dictionary<string, string> Accounts);

    /// <summary>The account whose play state <paramref name="user"/> sees: linked, else same name, else the default.</summary>
    private async Task<string?> AccountAsync(ConnectedMediaServer server, LinkedUser? user, CancellationToken ct) =>
        Trimmed(user?.Accounts.GetValueOrDefault(server.Server.Name))
        ?? (user is null ? null : await accounts.FindByNameAsync(server, user.Username, ct))
        ?? Trimmed(server.Connection.DefaultAccount);

    private static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task<T?> TryAsync<T>(string server, string title, Func<CancellationToken, Task<T?>> read, CancellationToken ct) where T : class
    {
        try
        {
            return await read(ct);
        }
        catch (MediaServerException ex)
        {
            // Play status is a convenience: an unreachable server is just left out.
            logger.LogWarning("Cannot read the play status of {Title} from {Server}: {Error}", title, server, ex.Message);
            return null;
        }
    }
}
