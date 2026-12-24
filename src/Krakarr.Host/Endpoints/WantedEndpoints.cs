using Krakarr.Core.Domain;
using Krakarr.Core.Jobs;
using Krakarr.Core.Querying;
using Krakarr.Data;
using Krakarr.Media.CustomFormats;
using Krakarr.Movies;
using Krakarr.Series;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Endpoints;

/// <summary>A monitored movie or episode without a file, or with one below its quality profile's cutoff.</summary>
/// <param name="Id">The movie's or the episode's id: what a search names.</param>
/// <param name="Title">Movie or series title.</param>
/// <param name="Quality">The current file's quality (cutoff list only).</param>
/// <param name="Cutoff">The quality the profile upgrades until (cutoff list only).</param>
/// <param name="ScoreBelow">The file reached the quality cutoff, but not the custom format score to upgrade until.</param>
public sealed record WantedItem(
    int Id, int? MovieId, int? SeriesId, string Title, int Year, int? SeasonNumber, int? EpisodeNumber, string? EpisodeTitle, DateOnly? AirDate,
    string? Quality, string? Cutoff, bool ScoreBelow, bool Downloading);

public sealed record WantedPage(IReadOnlyList<WantedItem> Items, int Page, int PageSize, int Total, int LibraryTotal);

public sealed record WantedCount(int Movies, int Episodes);

/// <param name="Missing">Monitored, out and without a file.</param>
/// <param name="Cutoff">Monitored, with a file the quality profile would still upgrade.</param>
public sealed record WantedCounts(WantedCount Missing, WantedCount Cutoff);

/// <param name="Type"><c>movies</c> or <c>episodes</c>.</param>
/// <param name="Q">Text in the movie, series or episode title.</param>
public sealed record WantedFilter(string? Type, string? Q);

/// <param name="Ids">Movie or episode ids; null = everything on the list.</param>
public sealed record WantedSearchRequest(IReadOnlyList<int>? Ids);

/// <summary>An episode with its series, joined because episodes have no navigation to it.</summary>
internal sealed class WantedEpisode
{
    public required Episode Episode { get; init; }
    public required Core.Domain.Series Series { get; init; }
}

/// <summary>The library's wanted movies and episodes, as queries.</summary>
public sealed class WantedService(KrakarrDbContext db, CustomFormatCache formats, TimeProvider time)
{
    private DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    public IQueryable<Movie> MissingMovies() =>
        db.Movies.AsNoTracking().Where(m => m.Monitored && m.MovieFileId == null).Where(MovieReleases.IsAvailableExpression(Today));

    /// <summary>Regular episodes only: specials are rarely wanted, and would swamp the list.</summary>
    internal IQueryable<WantedEpisode> MissingEpisodes()
    {
        var today = Today;
        return MonitoredEpisodes().Where(x => x.Episode.EpisodeFileId == null && x.Episode.AirDate != null && x.Episode.AirDate <= today);
    }

    public async Task<IQueryable<Movie>> CutoffMoviesAsync(CancellationToken ct)
    {
        var (below, scored) = await CutoffsAsync(ct);
        var movies = db.Movies.AsNoTracking().Where(m => m.Monitored && m.MovieFileId != null)
            .Where(MovieReleases.IsAvailableExpression(Today));
        var ids = new List<int>();
        if (scored.Count > 0)
        {
            var profileIds = scored.Keys.ToList();
            var set = await formats.GetAsync(db.CustomFormats, ct);
            var rows = movies.Where(m => profileIds.Contains(m.QualityProfileId))
                .Select(m => new { m.Id, m.QualityProfileId, m.MovieFile!.CustomFormatIds, m.MovieFile.SceneName });
            await foreach (var r in rows.AsAsyncEnumerable().WithCancellation(ct))
                if (ScoreBelow(scored[r.QualityProfileId], set, r.CustomFormatIds, r.SceneName)) ids.Add(r.Id);
        }

        return movies.Where(m => below.Contains(m.QualityProfileId * QualityKey + m.MovieFile!.QualityId) || ids.Contains(m.Id));
    }

    internal async Task<IQueryable<WantedEpisode>> CutoffEpisodesAsync(CancellationToken ct)
    {
        var (below, scored) = await CutoffsAsync(ct);
        var today = Today;
        var episodes = MonitoredEpisodes().Where(x => x.Episode.EpisodeFileId != null && x.Episode.AirDate != null && x.Episode.AirDate <= today);
        var ids = new List<int>();
        if (scored.Count > 0)
        {
            var profileIds = scored.Keys.ToList();
            var set = await formats.GetAsync(db.CustomFormats, ct);
            var rows = episodes.Where(x => profileIds.Contains(x.Series.QualityProfileId))
                .Select(x => new { x.Episode.Id, x.Series.QualityProfileId, x.Episode.EpisodeFile!.CustomFormatIds, x.Episode.EpisodeFile.SceneName });
            await foreach (var r in rows.AsAsyncEnumerable().WithCancellation(ct))
                if (ScoreBelow(scored[r.QualityProfileId], set, r.CustomFormatIds, r.SceneName)) ids.Add(r.Id);
        }

        return episodes.Where(x => below.Contains(x.Series.QualityProfileId * QualityKey + x.Episode.EpisodeFile!.QualityId) || ids.Contains(x.Episode.Id));
    }

    private IQueryable<WantedEpisode> MonitoredEpisodes() =>
        from e in db.Episodes.AsNoTracking()
        join s in db.Series on e.SeriesId equals s.Id
        where e.Monitored && s.Monitored && e.SeasonNumber > 0
        select new WantedEpisode { Episode = e, Series = s };

    /// <summary>Above every quality id, so a profile and a quality make one number SQL can look up in a list.</summary>
    private const int QualityKey = 1000;

    /// <summary>
    /// The profile and quality pairs below the profile's cutoff, and the profiles whose files may also fall short on custom
    /// format score. The score can't be computed in SQL (it follows the current formats), so only those files are read.
    /// Same rule as <see cref="FormatUpgrade.CutoffNotMet"/>.
    /// </summary>
    private async Task<(List<int> Below, Dictionary<int, QualityProfile> Scored)> CutoffsAsync(CancellationToken ct)
    {
        var profiles = await db.QualityProfiles.AsNoTracking().Where(p => p.UpgradeAllowed).ToListAsync(ct);
        var below = profiles
            .SelectMany(p => Qualities.All.Where(q => q.Weight < Qualities.FindById(p.CutoffQualityId).Weight).Select(q => p.Id * QualityKey + q.Id))
            .ToList();
        var scored = profiles.Where(p => p.CutoffFormatScore > 0 || p.FormatScores.Any(s => s.Score < 0)).ToDictionary(p => p.Id);
        return (below, scored);
    }

    private static bool ScoreBelow(QualityProfile profile, CustomFormatSet set, List<int>? formatIds, string? sceneName) =>
        set.ScoreOf(new MovieFile { RelativePath = string.Empty, CustomFormatIds = formatIds, SceneName = sceneName }, profile) < profile.CutoffFormatScore;
}

/// <summary>
/// What the library still wants: missing movies and episodes, and files below their profile's cutoff. For staff
/// (<see cref="Auth.RoleAccess"/>'s default).
/// </summary>
public static class WantedEndpoints
{
    public const int DefaultPageSize = 60;
    public const int MaxPageSize = 200;

    public static IEndpointRouteBuilder MapWantedEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/wanted").WithTags("Wanted");
        group.MapGet("/counts", CountsAsync);
        foreach (var cutoff in new[] { false, true })
        {
            var list = cutoff ? "/cutoff" : "/missing";
            group.MapGet(list, ([AsParameters] WantedFilter filter, [AsParameters] SortQuery sort, [AsParameters] PageQuery page,
                WantedService wanted, KrakarrDbContext db, CancellationToken ct) => ListAsync(cutoff, filter, sort, page, wanted, db, ct));
            // Matching ids in display order, for "Select all" and Shift+click range selection across pages.
            group.MapGet($"{list}/ids", ([AsParameters] WantedFilter filter, [AsParameters] SortQuery sort, WantedService wanted, CancellationToken ct) =>
                IdsAsync(cutoff, filter, sort, wanted, ct));
            group.MapPost($"{list}/search", ([AsParameters] WantedFilter filter, WantedSearchRequest request, WantedService wanted,
                ICommandQueue commands, CancellationToken ct) => SearchAsync(cutoff, filter, request, wanted, commands, ct));
        }

        return app;
    }

    private static async Task<WantedCounts> CountsAsync(WantedService wanted, CancellationToken ct) => new(
        new(await wanted.MissingMovies().CountAsync(ct), await wanted.MissingEpisodes().CountAsync(ct)),
        new(await (await wanted.CutoffMoviesAsync(ct)).CountAsync(ct), await (await wanted.CutoffEpisodesAsync(ct)).CountAsync(ct)));

    private static async Task<IResult> ListAsync(
        bool cutoff, WantedFilter filter, SortQuery sort, PageQuery page, WantedService wanted, KrakarrDbContext db, CancellationToken ct)
    {
        var paging = page.Clamp(DefaultPageSize, MaxPageSize);
        if (IsMovies(filter) is not { } movies) return UnknownType(filter);
        return movies
            ? await ListMoviesAsync(cutoff, filter, sort, paging, wanted, db, ct)
            : await ListEpisodesAsync(cutoff, filter, sort, paging, wanted, db, ct);
    }

    private static async Task<IResult> ListMoviesAsync(
        bool cutoff, WantedFilter filter, SortQuery sort, PageRequest paging, WantedService wanted, KrakarrDbContext db, CancellationToken ct)
    {
        var all = await MoviesAsync(cutoff, wanted, ct);
        var query = Matching(all, filter.Q);
        if (Sorted(query, sort) is not { } ordered) return UnknownSort(sort);
        var total = await query.CountAsync(ct);
        var rows = await ordered.Skip(paging.Skip).Take(paging.PageSize)
            .Select(m => new
            {
                m.Id, m.Title, m.Year,
                QualityId = m.MovieFile != null ? m.MovieFile.QualityId : (int?)null,
                CutoffId = m.QualityProfile!.CutoffQualityId,
            })
            .ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var downloading = await db.Downloads.AsNoTracking()
            .Where(d => !d.Imported && d.ImportMessage == null && d.MovieId != null && ids.Contains(d.MovieId.Value))
            .Select(d => d.MovieId!.Value).ToListAsync(ct);
        var items = rows.Select(r => new WantedItem(
            r.Id, r.Id, null, r.Title, r.Year, null, null, null, null,
            QualityName(r.QualityId), CutoffName(r.QualityId, r.CutoffId), MeetsQuality(r.QualityId, r.CutoffId), downloading.Contains(r.Id))).ToList();
        return Results.Ok(new WantedPage(items, paging.Page, paging.PageSize, total, await LibraryTotalAsync(all, filter, total, ct)));
    }

    private static async Task<IResult> ListEpisodesAsync(
        bool cutoff, WantedFilter filter, SortQuery sort, PageRequest paging, WantedService wanted, KrakarrDbContext db, CancellationToken ct)
    {
        var all = await EpisodesAsync(cutoff, wanted, ct);
        var query = Matching(all, filter.Q);
        if (Sorted(query, sort) is not { } ordered) return UnknownSort(sort);
        var total = await query.CountAsync(ct);
        var rows = await ordered.Skip(paging.Skip).Take(paging.PageSize)
            .Select(x => new
            {
                x.Episode.Id, x.Episode.SeriesId, x.Series.Title, x.Series.Year, x.Episode.SeasonNumber, x.Episode.EpisodeNumber,
                EpisodeTitle = x.Episode.Title, x.Episode.AirDate,
                QualityId = x.Episode.EpisodeFile != null ? x.Episode.EpisodeFile.QualityId : (int?)null,
                CutoffId = x.Series.QualityProfile!.CutoffQualityId,
            })
            .ToListAsync(ct);
        var seriesIds = rows.Select(r => r.SeriesId).Distinct().ToList();
        var downloading = (await db.Downloads.AsNoTracking()
            .Where(d => !d.Imported && d.ImportMessage == null && d.SeriesId != null && seriesIds.Contains(d.SeriesId.Value))
            .Select(d => d.EpisodeIds).ToListAsync(ct)).SelectMany(e => e).ToHashSet();
        var items = rows.Select(r => new WantedItem(
            r.Id, null, r.SeriesId, r.Title, r.Year, r.SeasonNumber, r.EpisodeNumber, r.EpisodeTitle, r.AirDate,
            QualityName(r.QualityId), CutoffName(r.QualityId, r.CutoffId), MeetsQuality(r.QualityId, r.CutoffId), downloading.Contains(r.Id))).ToList();
        return Results.Ok(new WantedPage(items, paging.Page, paging.PageSize, total, await LibraryTotalAsync(all, filter, total, ct)));
    }

    private static async Task<IResult> IdsAsync(bool cutoff, WantedFilter filter, SortQuery sort, WantedService wanted, CancellationToken ct)
    {
        if (IsMovies(filter) is not { } movies) return UnknownType(filter);
        var ids = movies
            ? Sorted(Matching(await MoviesAsync(cutoff, wanted, ct), filter.Q), sort)?.Select(m => m.Id)
            : Sorted(Matching(await EpisodesAsync(cutoff, wanted, ct), filter.Q), sort)?.Select(x => x.Episode.Id);
        return ids is null ? UnknownSort(sort) : Results.Ok(await ids.Take(BulkLimits.MaxIds).ToListAsync(ct));
    }

    /// <summary>Searches the indexers for the given items, or for the whole list, and downloads the best releases.</summary>
    private static async Task<IResult> SearchAsync(
        bool cutoff, WantedFilter filter, WantedSearchRequest request, WantedService wanted, ICommandQueue commands, CancellationToken ct)
    {
        if (IsMovies(filter) is not { } movies) return UnknownType(filter);
        IReadOnlyList<int>? ids = null;
        if (request.Ids is not null && (ids = BulkLimits.Clean(request.Ids)) is null)
            return Results.Problem(BulkLimits.InvalidMessage, statusCode: StatusCodes.Status400BadRequest);
        var command = movies
            ? await SearchMoviesAsync(cutoff, filter, ids, wanted, commands, ct)
            : await SearchEpisodesAsync(cutoff, filter, ids, wanted, commands, ct);
        return command is null ? Results.NotFound() : Results.Accepted(value: command);
    }

    private static async Task<CommandInfo?> SearchMoviesAsync(
        bool cutoff, WantedFilter filter, IReadOnlyList<int>? ids, WantedService wanted, ICommandQueue commands, CancellationToken ct)
    {
        var query = Matching(await MoviesAsync(cutoff, wanted, ct), filter.Q);
        if (ids is not null) query = query.Where(m => ids.Contains(m.Id));
        var movieIds = await query.OrderBy(m => m.SortTitle).ThenBy(m => m.Id).Select(m => m.Id).Take(BulkLimits.MaxIds).ToListAsync(ct);
        if (movieIds.Count == 0) return null;
        return LibraryBulkOperations.EnqueueBulkSearch(
            commands,
            $"Search wanted: {movieIds.Count} movie(s)",
            movieIds,
            async (sp, id, token) =>
            {
                await sp.GetRequiredService<MovieService>().AutoSearchAsync(id, token);
                return false;
            },
            (searched, _) => $"Searched {searched} movie(s)");
    }

    private static async Task<CommandInfo?> SearchEpisodesAsync(
        bool cutoff, WantedFilter filter, IReadOnlyList<int>? ids, WantedService wanted, ICommandQueue commands, CancellationToken ct)
    {
        var query = Matching(await EpisodesAsync(cutoff, wanted, ct), filter.Q);
        if (ids is not null) query = query.Where(x => ids.Contains(x.Episode.Id));
        var episodes = await query.OrderBy(x => x.Series.SortTitle).ThenBy(x => x.Series.Id).ThenBy(x => x.Episode.Id)
            .Select(x => new { x.Episode.Id, x.Episode.SeriesId }).Take(BulkLimits.MaxIds).ToListAsync(ct);
        if (episodes.Count == 0) return null;
        // One search per series, so its episodes can share season packs.
        var bySeries = episodes.GroupBy(e => e.SeriesId).ToDictionary(g => g.Key, g => g.Select(e => e.Id).ToArray());
        return LibraryBulkOperations.EnqueueBulkSearch(
            commands,
            $"Search wanted: {episodes.Count} episode(s)",
            bySeries.Keys.ToList(),
            async (sp, id, token) =>
            {
                await sp.GetRequiredService<SeriesService>().AutoSearchAsync(id, null, bySeries[id], token);
                return false;
            },
            (searched, _) => $"Searched {episodes.Count} episode(s) of {searched} series");
    }

    private static async Task<IQueryable<Movie>> MoviesAsync(bool cutoff, WantedService wanted, CancellationToken ct) =>
        cutoff ? await wanted.CutoffMoviesAsync(ct) : wanted.MissingMovies();

    private static async Task<IQueryable<WantedEpisode>> EpisodesAsync(bool cutoff, WantedService wanted, CancellationToken ct) =>
        cutoff ? await wanted.CutoffEpisodesAsync(ct) : wanted.MissingEpisodes();

    private static IQueryable<Movie> Matching(IQueryable<Movie> query, string? q)
    {
        if (string.IsNullOrWhiteSpace(q)) return query;
        var term = q.Trim().ToLowerInvariant();
        return query.Where(m => m.Title.ToLower().Contains(term));
    }

    private static IQueryable<WantedEpisode> Matching(IQueryable<WantedEpisode> query, string? q)
    {
        if (string.IsNullOrWhiteSpace(q)) return query;
        var term = q.Trim().ToLowerInvariant();
        return query.Where(x => x.Series.Title.ToLower().Contains(term) || (x.Episode.Title != null && x.Episode.Title.ToLower().Contains(term)));
    }

    /// <summary>By title unless asked otherwise; null for an unknown sort key.</summary>
    private static IOrderedQueryable<Movie>? Sorted(IQueryable<Movie> query, SortQuery sort)
    {
        var desc = sort.Desc ?? false;
        return sort.Sort?.ToLowerInvariant() switch
        {
            null or "" or "title" => query.OrderByDirection(m => m.SortTitle, desc).ThenBy(m => m.Id),
            // Unknown years (0) go last, whatever the direction.
            "date" => query.OrderBy(m => m.Year == 0).ThenByDirection(m => m.Year, desc).ThenBy(m => m.SortTitle).ThenBy(m => m.Id),
            "quality" => query.OrderByDirection(m => m.MovieFile!.QualityId, desc).ThenBy(m => m.SortTitle).ThenBy(m => m.Id),
            _ => null,
        };
    }

    /// <summary>Latest aired first unless asked otherwise; null for an unknown sort key.</summary>
    private static IOrderedQueryable<WantedEpisode>? Sorted(IQueryable<WantedEpisode> query, SortQuery sort)
    {
        var key = string.IsNullOrEmpty(sort.Sort) ? "date" : sort.Sort.ToLowerInvariant();
        var desc = sort.Desc ?? (string.IsNullOrEmpty(sort.Sort));
        IOrderedQueryable<WantedEpisode>? ordered = key switch
        {
            "title" => query.OrderByDirection(x => x.Series.SortTitle, desc),
            "date" => query.OrderByDirection(x => x.Episode.AirDate, desc).ThenBy(x => x.Series.SortTitle),
            "quality" => query.OrderByDirection(x => x.Episode.EpisodeFile!.QualityId, desc).ThenBy(x => x.Series.SortTitle),
            _ => null,
        };
        return ordered?.ThenBy(x => x.Series.Id).ThenBy(x => x.Episode.SeasonNumber).ThenBy(x => x.Episode.EpisodeNumber).ThenBy(x => x.Episode.Id);
    }

    /// <summary>The whole list's size; the same as the filtered one without a search text.</summary>
    private static Task<int> LibraryTotalAsync<T>(IQueryable<T> all, WantedFilter filter, int total, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(filter.Q) ? Task.FromResult(total) : all.CountAsync(ct);

    private static string? QualityName(int? qualityId) => qualityId is { } id ? Qualities.FindById(id).Name : null;

    private static string? CutoffName(int? qualityId, int cutoffId) => qualityId is null ? null : Qualities.FindById(cutoffId).Name;

    /// <summary>On the cutoff list with a good enough quality: the custom format score is what falls short.</summary>
    private static bool MeetsQuality(int? qualityId, int cutoffId) =>
        qualityId is { } id && Qualities.FindById(id).Weight >= Qualities.FindById(cutoffId).Weight;

    /// <summary>True for movies, false for episodes, null when the request names neither.</summary>
    private static bool? IsMovies(WantedFilter filter) => filter.Type?.ToLowerInvariant() switch
    {
        "movies" => true,
        "episodes" => false,
        _ => null,
    };

    private static IResult UnknownType(WantedFilter filter) =>
        Results.Problem($"Unknown type '{filter.Type}'. Use movies or episodes.", statusCode: StatusCodes.Status400BadRequest);

    private static IResult UnknownSort(SortQuery sort) =>
        Results.Problem($"Unknown sort '{sort.Sort}'. Use one of: title, date, quality.", statusCode: StatusCodes.Status400BadRequest);
}
