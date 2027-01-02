using Krakarr.Data;
using Krakarr.Host.Auth;
using Krakarr.MediaServers;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Integrations;

/// <summary>A title's page in a media server.</summary>
/// <param name="Url">Null when the server doesn't have the title (yet) or can't be reached.</param>
public sealed record MediaServerLink(string Server, string DisplayName, string? Url);

/// <summary>What the media servers say about library titles: links to their pages and play status. Readable by every user.</summary>
public static class MediaServerTitleEndpoints
{
    private const string Tag = "Media servers";

    /// <summary>
    /// The <c>mediaserver-links</c> list the servers in use that can open titles, and are empty when nothing is downloaded yet.
    /// The <c>playstatus</c> ones list the servers set up to report it that have the title.
    /// </summary>
    public static IEndpointRouteBuilder MapMediaServerTitleEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/movies/{id:int}/mediaserver-links", MovieLinksAsync).WithTags(Tag);
        app.MapGet("/api/v1/series/{id:int}/mediaserver-links", SeriesLinksAsync).WithTags(Tag);
        app.MapGet("/api/v1/series/{id:int}/episodes/{episodeId:int}/mediaserver-links", EpisodeLinksAsync).WithTags(Tag);

        app.MapGet("/api/v1/movies/{id:int}/playstatus", async (int id, HttpContext http, PlayStatusService playStatus, CancellationToken ct) =>
            await playStatus.MovieAsync(id, http.User.GetUserId(), ct) is { } states ? Results.Ok(states) : Results.NotFound()).WithTags(Tag);
        app.MapGet("/api/v1/series/{id:int}/playstatus", async (int id, HttpContext http, PlayStatusService playStatus, CancellationToken ct) =>
            await playStatus.SeriesAsync(id, http.User.GetUserId(), ct) is { } states ? Results.Ok(states) : Results.NotFound()).WithTags(Tag);
        return app;
    }

    private static async Task<IResult> MovieLinksAsync(int id, KrakarrDbContext db, MediaServerDirectory servers, ILogger<MediaServerLink> logger, CancellationToken ct)
    {
        var movie = await db.Movies.AsNoTracking().Where(m => m.Id == id)
            .Select(m => new { m.Title, m.OriginalTitle, m.Year, m.TmdbId, m.ImdbId, HasFile = m.MovieFileId != null })
            .FirstOrDefaultAsync(ct);
        if (movie is null) return Results.NotFound();
        if (!movie.HasFile) return Results.Ok(Array.Empty<MediaServerLink>());
        var lookup = new MediaServerLookup(MediaServerTitleKind.Movie, movie.Title, movie.OriginalTitle, movie.Year, movie.TmdbId, null, movie.ImdbId);
        return Results.Ok(await LinksAsync(servers, lookup, null, logger, ct));
    }

    private static async Task<IResult> SeriesLinksAsync(int id, KrakarrDbContext db, MediaServerDirectory servers, ILogger<MediaServerLink> logger, CancellationToken ct)
    {
        if (await SeriesAsync(db, id, ct) is not { } lookup) return Results.NotFound();
        if (!await db.EpisodeFiles.AnyAsync(f => f.SeriesId == id, ct)) return Results.Ok(Array.Empty<MediaServerLink>());
        return Results.Ok(await LinksAsync(servers, lookup, null, logger, ct));
    }

    private static async Task<IResult> EpisodeLinksAsync(int id, int episodeId, KrakarrDbContext db, MediaServerDirectory servers, ILogger<MediaServerLink> logger, CancellationToken ct)
    {
        var episode = await db.Episodes.AsNoTracking().Where(e => e.Id == episodeId && e.SeriesId == id)
            .Select(e => new { e.SeasonNumber, e.EpisodeNumber, e.TmdbId, e.TvdbId, HasFile = e.EpisodeFileId != null })
            .FirstOrDefaultAsync(ct);
        if (episode is null || await SeriesAsync(db, id, ct) is not { } lookup) return Results.NotFound();
        if (!episode.HasFile) return Results.Ok(Array.Empty<MediaServerLink>());
        return Results.Ok(await LinksAsync(servers, lookup, new(episode.SeasonNumber, episode.EpisodeNumber, episode.TmdbId, episode.TvdbId), logger, ct));
    }

    private static Task<MediaServerLookup?> SeriesAsync(KrakarrDbContext db, int id, CancellationToken ct) =>
        db.Series.AsNoTracking().Where(s => s.Id == id)
            .Select(s => new MediaServerLookup(MediaServerTitleKind.Series, s.MetadataTitle != "" ? s.MetadataTitle : s.Title, null, s.Year, s.TmdbId, s.TvdbId, s.ImdbId))
            .FirstOrDefaultAsync(ct);

    private static async Task<MediaServerLink[]> LinksAsync(MediaServerDirectory servers, MediaServerLookup title, MediaServerEpisodeLookup? episode, ILogger logger, CancellationToken ct)
    {
        var connected = (await servers.ConnectedAsync(ct)).Where(s => s.Can(MediaServerFeatures.Links));
        return await Task.WhenAll(connected.Select(async s => new MediaServerLink(s.Server.Name, s.Server.DisplayName, await UrlAsync(s, title, episode, logger, ct))));
    }

    private static async Task<string?> UrlAsync(ConnectedMediaServer server, MediaServerLookup title, MediaServerEpisodeLookup? episode, ILogger logger, CancellationToken ct)
    {
        var settings = server.Connection.Settings;
        try
        {
            var item = await server.Server.FindAsync(settings, title, null, ct);
            // One season's episodes: the only way to match a multi-episode file by its range.
            if (item is not null && episode is not null)
                item = MediaServerMatching.MatchEpisode(await server.Server.EpisodesAsync(settings, item, episode.SeasonNumber, null, ct), episode);
            return item is null ? null : server.Server.LinkTo(settings, item);
        }
        catch (MediaServerException ex)
        {
            // The link is a convenience: an unreachable server just hides it.
            logger.LogWarning("Cannot look up {Title} on {Server}: {Error}", title.Title, server.Server.DisplayName, ex.Message);
            return null;
        }
    }
}
