using System.Linq.Expressions;
using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Core.Domain;
using Krakarr.Core.Jobs;
using Krakarr.Core.Querying;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Krakarr.Media.Files;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Movies;

public sealed record ReleaseDateDto(DateOnly Date, string Country);

/// <param name="Region">Date in the configured release region, when it has one.</param>
/// <param name="Earliest">Earliest date in any country.</param>
public sealed record MovieReleaseDto(ReleaseDateType Type, ReleaseDateDto? Region, ReleaseDateDto? Earliest);

public sealed record MovieFileDto(int Id, string RelativePath, long Size, string Quality, string? ReleaseGroup, DateTimeOffset DateAdded,
    Krakarr.Media.Files.MediaInfoDto? MediaInfo = null);

public sealed record MovieDto
{
    public int Id { get; init; }
    public int TmdbId { get; init; }
    public string? ImdbId { get; init; }
    public required string Title { get; init; }
    public string? OriginalTitle { get; init; }
    public int Year { get; init; }
    public string? Overview { get; init; }
    public string? PosterUrl { get; init; }
    public string? FanartUrl { get; init; }
    public int Runtime { get; init; }
    public MovieStatus Status { get; init; }
    public DateOnly? InCinemas { get; init; }
    public DateOnly? DigitalRelease { get; init; }
    public DateOnly? PhysicalRelease { get; init; }
    /// <summary>Theatrical, digital and physical dates: in the release region and earliest worldwide.</summary>
    public IReadOnlyList<MovieReleaseDto> Releases { get; init; } = [];
    public string? ReleaseRegion { get; init; }
    public MinimumAvailability MinimumAvailability { get; init; }
    /// <summary>The movie reached its minimum availability, so automatic searches run.</summary>
    public bool IsAvailable { get; init; }
    public bool Monitored { get; init; }
    public int QualityProfileId { get; init; }
    /// <summary>The movie's own wanted audio languages; null = the global default (<c>GET /languages</c>).</summary>
    public IReadOnlyList<string>? Languages { get; init; }
    public required string Path { get; init; }
    /// <summary>Library the title is listed in (see <c>GET /libraries</c>).</summary>
    public int LibraryId { get; init; }
    public DateTimeOffset Added { get; init; }
    public bool HasFile { get; init; }
    public MovieFileDto? MovieFile { get; init; }
    /// <summary>Progress (0-100) of an active download, if any.</summary>
    public double? DownloadProgress { get; init; }
    /// <summary>Local id of the TMDB collection the movie belongs to (see <c>GET /movies/collections</c>).</summary>
    public int? CollectionId { get; init; }
    /// <summary>Scores and facts from OMDb, as last stored; null when OMDb hasn't been asked yet.</summary>
    public OmdbInfo? Omdb { get; init; }
}

/// <summary>Row of the library grid: only what the movie list shows, so the whole library stays a small payload.</summary>
/// <param name="IsAvailable">The movie reached its minimum availability: without a file it is missing, otherwise not released yet.</param>
public sealed record MovieListItemDto(int Id, string Title, int Year, string? PosterUrl, bool Monitored, bool HasFile, string? Quality, double? DownloadProgress, int? CollectionId,
    double? ImdbRating = null, int? RottenTomatoes = null, bool IsAvailable = true);

/// <summary>Summary of one collection section (or "Other movies") matching the current movie list filter.</summary>
public sealed record MovieCollectionGroupDto(string Key, int? CollectionId, string Title, int Count, int Downloaded);

/// <summary>One page of the movie library list.</summary>
public sealed record MovieListPageDto(
    IReadOnlyList<MovieListItemDto> Items,
    int Page,
    int PageSize,
    int Total,
    int LibraryTotal,
    IReadOnlyList<MovieCollectionGroupDto>? Groups = null);

/// <summary>A collection card: how many of its library movies match the list filter, and how many of those are downloaded.</summary>
public sealed record MovieCollectionDto(int Id, int TmdbId, string Name, string? PosterUrl, int Count, int Downloaded);

/// <summary>A collection with its library movies, in release order.</summary>
public sealed record MovieCollectionDetailsDto(int Id, int TmdbId, string Name, string? PosterUrl, string? FanartUrl, IReadOnlyList<MovieListItemDto> Movies);

/// <param name="Languages">Wanted audio languages, most preferred first; null = use the global default.</param>
/// <param name="LibraryId">Moves the movie to this movie library; null keeps it. The files stay where they are.</param>
public sealed record UpdateMovieRequest(bool Monitored, int QualityProfileId, MinimumAvailability? MinimumAvailability = null, IReadOnlyList<string>? Languages = null,
    int? LibraryId = null);

public sealed record ReleaseDecisionDto(ReleaseInfo Release, string Quality, int QualityWeight, bool Approved, IReadOnlyList<string> Rejections, IReadOnlyList<string> Languages,
    IReadOnlyList<string> CustomFormats, int CustomFormatScore) : IReleaseRow<ReleaseDecisionDto>
{
    public ReleaseDecisionDto WithRelease(ReleaseInfo release) => this with { Release = release };

    public static ReleaseDecisionDto From(ReleaseDecision d) => new(d.Release, d.Quality.Name, d.Quality.Weight, d.Approved, d.Rejections, d.Languages,
        d.CustomFormats.Select(f => f.Name).ToList(), d.CustomFormatScore);
}

public sealed record GrabMovieReleaseRequest(ReleaseInfo Release);

/// <summary>What the movie list endpoints read from, bound with [AsParameters].</summary>
public sealed record MovieListServices(HttpContext Http, KrakarrDbContext Db, ITorrentEngine Engine, TimeProvider Time);

/// <summary>The services that adding a movie needs, bound with [AsParameters].</summary>
public sealed record MovieAddServices(MovieService Movies, KrakarrDbContext Db, ICommandQueue Commands, ISettingsService Settings, TimeProvider Time);

/// <summary>What narrows the activity history.</summary>
/// <param name="EventType">A <see cref="HistoryEventType"/> name.</param>
/// <param name="Q">Text in the release or indexer name.</param>
public sealed record HistoryListFilter(int? MovieId, int? SeriesId, string? EventType, string? Q);

public static class MovieEndpoints
{
    public const int DefaultPageSize = 60;
    public const int MaxPageSize = 200;
    public const int HistoryDefaultPageSize = 50;
    public const int HistoryMaxPageSize = 500;

    /// <summary>
    /// History sort keys. Events sort in lifecycle order (grabbed, failed, imported, deleted, subtitle) and qualities by
    /// rank (catalogue ids are ordered by weight); entries without a quality or indexer go last.
    /// </summary>
    internal static readonly SortMap<HistoryEntry> HistorySort = new SortMap<HistoryEntry>(h => h.Id, "date")
        .Add("date", h => h.Date, defaultDesc: true)
        .Add("event", h => h.EventType)
        .Add("release", h => h.SourceTitle.ToLower())
        .Add("quality", h => h.QualityId, defaultDesc: true)
        .Add("indexer", h => h.Indexer!.ToLower());

    public static IEndpointRouteBuilder MapMovieEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/movies").WithTags("Movies");

        group.MapGet("/", ListAsync);

        // Matching movie ids in display order, for "Select all" and Shift+click range selection across pages.
        group.MapGet("/ids", ListIdsAsync);

        // Collections with at least one library movie matching the movie list's search and filter, as cards.
        group.MapGet("/collections", ListCollectionsAsync);
        group.MapGet("/collections/{id:int}", GetCollectionAsync);
        group.MapGet("/{id:int}", GetAsync);

        // Library import: scan a root folder for existing movie folders, then import selected ones in place.
        group.MapGet("/import/scan", ScanImportAsync);
        group.MapPost("/import", ImportAsync);
        group.MapGet("/lookup", LookupAsync);
        group.MapPost("/", AddAsync);
        group.MapPut("/{id:int}", UpdateAsync);

        // Alternate titles: metadata and scene titles are read-only, the user's own can be replaced.
        group.MapGet("/{id:int}/titles", GetTitlesAsync);
        group.MapPut("/{id:int}/titles", UpdateTitlesAsync);
        group.MapDelete("/{id:int}", DeleteMovieAsync);

        // Bulk actions on a multi-selection of the movie table.
        group.MapPut("/bulk", BulkEditAsync);
        group.MapPost("/bulk/search", BulkSearchAsync);
        group.MapPost("/bulk/refresh", BulkRefreshAsync);
        group.MapPost("/bulk/delete", BulkDeleteAsync);
        // A POST because the selection can be too long for a URL.
        group.MapPost("/bulk/organize/preview", PreviewBulkOrganizeAsync);
        group.MapPost("/bulk/organize", BulkOrganizeAsync);
        group.MapPost("/{id:int}/refresh", RefreshAsync);
        group.MapPost("/{id:int}/search", SearchAsync);
        // Organize: rename the existing file (and optionally the movie folder) to match the naming settings.
        group.MapGet("/{id:int}/organize", PreviewOrganizeAsync);
        group.MapPost("/{id:int}/organize", OrganizeAsync);

        // With "Accept: application/x-ndjson" the releases stream in as each indexer answers (SearchStream).
        group.MapGet("/{id:int}/releases", ListReleasesAsync);
        group.MapPost("/{id:int}/releases/grab", GrabReleaseAsync);
        app.MapDelete("/api/v1/moviefiles/{id:int}", DeleteMovieFileAsync).WithTags("Movies");

        // Activity history, sorted, filtered and paged in SQL so every entry can be reached however long it grows.
        app.MapGet("/api/v1/history", ListHistoryAsync).WithTags("History");

        app.MapMovieDiscoveryEndpoints();
        return app;
    }

    private static async Task<MovieListPageDto> ListAsync([AsParameters] PageQuery page, [AsParameters] LibraryListFilter filter, [AsParameters] SortQuery order,
        string? groupBy, [AsParameters] MovieListServices services, CancellationToken ct)
    {
        var (http, db, engine, time) = services;
        var today = MovieService.TodayOf(time);
        var paging = page.Clamp(DefaultPageSize, MaxPageSize);
        var progress = ActiveProgress(engine);
        var downloadingIds = progress.Keys.ToList();
        var userId = MediaSubscriptions.GetUserId(http.User);
        var grouped = string.Equals(groupBy, "collection", StringComparison.OrdinalIgnoreCase);

        var (filtered, isFiltered) = FilterMovies(db, filter, userId, downloadingIds, today);
        var total = await filtered.CountAsync(ct);
        var library = filter.Library;
        var libraryTotal = isFiltered ? await db.Movies.CountAsync(m => library == null || m.LibraryId == library, ct) : total;

        // Groups describe the whole result, so only the first page (which the client reads them from) carries them.
        List<MovieCollectionGroupDto>? groups = null;
        if (grouped && paging.Page == 1)
        {
            groups = await LoadGroupsAsync(db, filtered, ct);
        }

        IReadOnlyList<MovieListItemDto> items;
        if (paging.Skip >= total)
        {
            items = [];
        }
        else
        {
            // The grid only needs a handful of columns: skip overviews, paths and release dates.
            var rows = await SortMovies(filtered, order.Sort, order.Desc == true, grouped, downloadingIds, today)
                .Skip(paging.Skip).Take(paging.PageSize)
                .Select(MovieReleases.WithAvailability(today, (m, available) => new ListRow(
                    m.Id, m.Title, m.Year, m.PosterUrl, m.Monitored, m.CollectionId, m.MovieFile != null ? m.MovieFile.QualityId : (int?)null, m.ImdbRating, m.RottenTomatoes, available)))
                .ToListAsync(ct);
            items = rows.Select(m => new MovieListItemDto(
                m.Id, m.Title, m.Year, m.PosterUrl, m.Monitored, m.QualityId is not null,
                m.QualityId is { } qual ? Qualities.FindById(qual).Name : null,
                progress.TryGetValue(m.Id, out var p) ? p : null,
                m.CollectionId, m.ImdbRating, m.RottenTomatoes, m.IsAvailable)).ToList();
        }

        return new MovieListPageDto(items, paging.Page, paging.PageSize, total, libraryTotal, groups);
    }

    private static async Task<List<int>> ListIdsAsync([AsParameters] LibraryListFilter filter, [AsParameters] SortQuery order, string? groupBy,
        [AsParameters] MovieListServices services, CancellationToken ct)
    {
        var (http, db, engine, time) = services;
        var today = MovieService.TodayOf(time);
        var downloadingIds = ActiveProgress(engine).Keys.ToList();
        var userId = MediaSubscriptions.GetUserId(http.User);
        var grouped = string.Equals(groupBy, "collection", StringComparison.OrdinalIgnoreCase);
        var (filtered, _) = FilterMovies(db, filter, userId, downloadingIds, today);
        return await SortMovies(filtered, order.Sort, order.Desc == true, grouped, downloadingIds, today)
            .Select(m => m.Id)
            .Take(BulkLimits.MaxIds)
            .ToListAsync(ct);
    }

    private static async Task<List<MovieCollectionDto>> ListCollectionsAsync([AsParameters] LibraryListFilter filter, [AsParameters] MovieListServices services, CancellationToken ct)
    {
        var (http, db, engine, time) = services;
        var downloadingIds = ActiveProgress(engine).Keys.ToList();
        var (filtered, _) = FilterMovies(db, filter, MediaSubscriptions.GetUserId(http.User), downloadingIds, MovieService.TodayOf(time));
        var counts = await filtered
            .Where(m => m.CollectionId != null)
            .GroupBy(m => m.CollectionId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count(), Downloaded = g.Count(m => m.MovieFileId != null) })
            .ToDictionaryAsync(g => g.Id, ct);
        if (counts.Count == 0) return new List<MovieCollectionDto>();

        var ids = counts.Keys.ToList();
        var collections = await db.MovieCollections.AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .OrderBy(c => c.SortName).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.TmdbId, c.Name, c.PosterUrl })
            .ToListAsync(ct);
        return collections
            .Select(c => new MovieCollectionDto(c.Id, c.TmdbId, c.Name, c.PosterUrl, counts[c.Id].Count, counts[c.Id].Downloaded))
            .ToList();
    }

    private static async Task<IResult> GetCollectionAsync(int id, KrakarrDbContext db, ITorrentEngine engine, TimeProvider time, CancellationToken ct)
    {
        var collection = await db.MovieCollections.AsNoTracking()
            .Where(c => c.Id == id)
            .Select(c => new { c.Id, c.TmdbId, c.Name, c.PosterUrl, c.FanartUrl })
            .FirstOrDefaultAsync(ct);
        if (collection is null) return Results.NotFound();

        var progress = ActiveProgress(engine);
        var rows = await db.Movies.AsNoTracking()
            .Where(m => m.CollectionId == id)
            .OrderBy(m => m.Year == 0 ? 9999 : m.Year).ThenBy(m => m.SortTitle).ThenBy(m => m.Id)
            .Select(MovieReleases.WithAvailability(MovieService.TodayOf(time), (m, available) => new ListRow(
                m.Id, m.Title, m.Year, m.PosterUrl, m.Monitored, m.CollectionId, m.MovieFile != null ? m.MovieFile.QualityId : (int?)null, null, null, available)))
            .ToListAsync(ct);
        var movies = rows.Select(m => new MovieListItemDto(
            m.Id, m.Title, m.Year, m.PosterUrl, m.Monitored, m.QualityId is not null,
            m.QualityId is { } qual ? Qualities.FindById(qual).Name : null,
            progress.TryGetValue(m.Id, out var p) ? p : null,
            id, IsAvailable: m.IsAvailable)).ToList();
        return Results.Ok(new MovieCollectionDetailsDto(collection.Id, collection.TmdbId, collection.Name, collection.PosterUrl, collection.FanartUrl, movies));
    }

    private static async Task<IResult> GetAsync(int id, KrakarrDbContext db, ITorrentEngine engine, Krakarr.Data.ISettingsService settings, TimeProvider time, CancellationToken ct)
    {
        var movie = await db.Movies.AsNoTracking().Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (movie is null) return Results.NotFound();
        var wanted = (await settings.GetAsync<Krakarr.Core.Configuration.LanguageSettings>(ct)).For(movie.Languages);
        return Results.Ok(ToDto(movie, ActiveProgress(engine), await ReleaseRegionAsync(settings, ct), MovieService.TodayOf(time), wanted));
    }

    private static async Task<IResult> ScanImportAsync(int rootFolderId, KrakarrDbContext db, LibraryImport.MovieLibraryImport import, CancellationToken ct)
    {
        var root = await db.RootFolders.AsNoTracking().FirstOrDefaultAsync(r => r.Id == rootFolderId && r.MediaType == MediaType.Movie, ct);
        if (root is null) return Results.NotFound();
        if (!Directory.Exists(root.Path)) return Results.Problem($"Root folder {root.Path} is not accessible", statusCode: 400);
        return Results.Ok(await import.ScanAsync(root, ct));
    }

    private static async Task<IResult> ImportAsync(List<LibraryImport.MovieImportItem> items, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        if (items.Count == 0) return Results.Problem("Nothing to import", statusCode: 400);
        var roots = await db.RootFolders.AsNoTracking().Where(r => r.MediaType == MediaType.Movie).Select(r => r.Path).ToListAsync(ct);
        var invalid = items.Where(i => !roots.Any(r => Krakarr.Media.Files.MediaFolder.IsDirectChild(r, i.Path)) || !Directory.Exists(i.Path)).ToList();
        if (invalid.Count > 0)
        {
            return Results.Problem($"Not a folder inside a movie root folder: {string.Join(", ", invalid.Select(i => i.Path))}", statusCode: 400);
        }

        var command = commands.Enqueue($"Library import ({items.Count} movie(s))", async (sp, token) =>
        {
            var import = sp.GetRequiredService<LibraryImport.MovieLibraryImport>();
            var lines = new List<string>();
            foreach (var item in items)
            {
                try
                {
                    var line = await import.ImportAsync(item, token);
                    lines.Add(line);
                    if (item.SearchForMovie && line.Contains("no video file", StringComparison.Ordinal))
                    {
                        var movieId = await sp.GetRequiredService<KrakarrDbContext>().Movies.Where(m => m.TmdbId == item.TmdbId).Select(m => m.Id).FirstAsync(token);
                        await sp.GetRequiredService<MovieService>().AutoSearchAsync(movieId, token);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or MetadataException)
                {
                    lines.Add($"{System.IO.Path.GetFileName(item.Path)}: {ex.Message}");
                }
            }

            return string.Join(" · ", lines);
        });
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> LookupAsync(string term, ITmdbClient tmdb, KrakarrDbContext db, CancellationToken ct)
    {
        try
        {
            var (query, year) = SplitYear(term);
            var results = await tmdb.SearchAsync(query, year, ct);
            var ids = results.Select(r => r.TmdbId).ToList();
            var existing = await db.Movies.AsNoTracking().Where(m => ids.Contains(m.TmdbId)).ToDictionaryAsync(m => m.TmdbId, m => m.Id, ct);
            return Results.Ok(results.Select(r => r with { MovieId = existing.TryGetValue(r.TmdbId, out var mid) ? mid : null }));
        }
        catch (MetadataException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> AddAsync(AddMovieRequest req, HttpContext http, [AsParameters] MovieAddServices services, CancellationToken ct)
    {
        var (movies, db, commands, settings, time) = services;
        try
        {
            var movie = await movies.AddAsync(req, ct);
            await MediaSubscriptions.FollowAsAdderAsync(db, http.User, MediaType.Movie, movie.Id, ct);
            if (req.SearchForMovie && movie.Monitored)
            {
                var id = movie.Id;
                commands.Enqueue($"Search: {movie.Title}", async (sp, token) => await sp.GetRequiredService<MovieService>().AutoSearchAsync(id, token));
            }

            return Results.Created($"/api/v1/movies/{movie.Id}", ToDto(movie, new Dictionary<int, double>(), await ReleaseRegionAsync(settings, ct), MovieService.TodayOf(time)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or MetadataException)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> UpdateAsync(int id, UpdateMovieRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        var movie = await db.Movies.FindAsync([id], ct);
        if (movie is null) return Results.NotFound();
        if (!await db.QualityProfiles.AnyAsync(p => p.Id == req.QualityProfileId, ct))
            return Results.Problem("Quality profile does not exist", statusCode: 400);
        movie.Monitored = req.Monitored;
        movie.QualityProfileId = req.QualityProfileId;
        if (req.MinimumAvailability is { } availability) movie.MinimumAvailability = availability;
        movie.Languages = req.Languages is null ? null : MediaLanguages.Clean(req.Languages);
        if (req.LibraryId is { } libraryId && libraryId != movie.LibraryId)
        {
            if (!await db.LibraryHoldsAsync(libraryId, MediaType.Movie, ct))
                return Results.Problem("Library does not exist", statusCode: 400);
            movie.LibraryId = libraryId;
        }

        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> GetTitlesAsync(int id, KrakarrDbContext db, CancellationToken ct)
    {
        if (!await db.Movies.AnyAsync(m => m.Id == id, ct)) return Results.NotFound();
        var titles = await db.AlternateTitles.AsNoTracking().Where(t => t.MovieId == id).ToListAsync(ct);
        return Results.Ok(Media.Parsing.AlternateTitles.ToDtos(titles));
    }

    private static async Task<IResult> UpdateTitlesAsync(int id, UpdateAlternateTitlesRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        var movie = await db.Movies.Include(m => m.AlternateTitles).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (movie is null) return Results.NotFound();
        var (removed, error) = Media.Parsing.AlternateTitles.SetUserTitles(
            movie.AlternateTitles, req.Titles, [movie.Title], Media.Parsing.ReleaseParser.NormalizeTitle);
        if (error is not null) return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
        db.AlternateTitles.RemoveRange(removed);
        await db.SaveChangesAsync(ct);
        return Results.Ok(Media.Parsing.AlternateTitles.ToDtos(movie.AlternateTitles));
    }

    private static async Task<IResult> DeleteMovieAsync(int id, bool? deleteFiles, KrakarrDbContext db, ISettingsService settings, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        var movie = await db.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (movie is null) return Results.NotFound();
        if (await DeleteAsync(db, engine, mediaServers, RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct)), movie, deleteFiles == true, ct) is { } error)
            return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
        await MovieService.PruneCollectionsAsync(db, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> BulkEditAsync(BulkEditRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        var (ids, error) = await LibraryBulkOperations.ValidateBulkEditAsync(db, req, MediaType.Movie, ct);
        if (error is not null) return Results.Problem(error, statusCode: 400);
        var affected = await db.Movies.Where(m => ids!.Contains(m.Id)).ExecuteUpdateAsync(s =>
        {
            if (req.Monitored is { } monitored) s.SetProperty(m => m.Monitored, monitored);
            if (req.QualityProfileId is { } qualityProfileId) s.SetProperty(m => m.QualityProfileId, qualityProfileId);
            if (req.LibraryId is { } libraryId) s.SetProperty(m => m.LibraryId, libraryId);
        }, ct);
        return Results.Ok(new BulkResult(affected, []));
    }

    private static async Task<IResult> BulkSearchAsync(BulkIdsRequest req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var ids = await ExistingIdsAsync(db, requested, ct);
        if (ids.Count == 0) return Results.NotFound();
        var command = LibraryBulkOperations.EnqueueBulkSearch(
            commands,
            $"Search: {ids.Count} movie(s)",
            ids,
            async (sp, id, token) =>
            {
                var result = await sp.GetRequiredService<MovieService>().AutoSearchAsync(id, token);
                return result.Contains(": grabbed ", StringComparison.Ordinal);
            },
            (searched, grabbed) => $"Searched {searched} movie(s), grabbed {grabbed}");
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> BulkRefreshAsync(BulkIdsRequest req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var ids = await ExistingIdsAsync(db, requested, ct);
        if (ids.Count == 0) return Results.NotFound();
        var command = commands.Enqueue($"Refresh: {ids.Count} movie(s)", (sp, token) => RefreshManyAsync(sp, ids, token));
        return Results.Accepted(value: command);
    }

    private static Task<string?> RefreshManyAsync(IServiceProvider sp, List<int> ids, CancellationToken token) =>
        LibraryBulkOperations.RefreshManyAsync(sp, ids, new BulkRefresh<Movie>(
            LoadItem: (_, scopedDb, id, ct) => scopedDb.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == id, ct),
            Refresh: (s, movie, ct) => s.GetRequiredService<MovieService>().RefreshAsync(movie, ct),
            RescanDisk: (s, movie, ct) => s.GetRequiredService<MovieService>().RescanDiskAsync(movie, ct),
            ItemLabel: "movie(s)",
            AfterAll: MovieService.PruneCollectionsAsync), token);

    private static async Task<IResult> BulkDeleteAsync(BulkDeleteRequest req, KrakarrDbContext db, ISettingsService settings, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } ids) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var bin = RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct));
        var result = await LibraryBulkOperations.DeleteManyAsync(
            db,
            ids,
            (id, token) => db.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == id, token),
            (movie, token) => DeleteAsync(db, engine, mediaServers, bin, movie, req.DeleteFiles, token),
            ct,
            token => MovieService.PruneCollectionsAsync(db, token));
        return Results.Ok(result);
    }

    private static async Task<IResult> RefreshAsync(int id, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
        if (movie is null) return Results.NotFound();
        var command = commands.Enqueue($"Refresh: {movie.Title}", async (sp, token) =>
        {
            var scopedDb = sp.GetRequiredService<KrakarrDbContext>();
            var service = sp.GetRequiredService<MovieService>();
            var loaded = await scopedDb.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == id, token)
                ?? throw new KeyNotFoundException();
            await service.RefreshAsync(loaded, token);
            await MovieService.PruneCollectionsAsync(scopedDb, token);
            return loaded.MovieFile is { } f
                ? $"{loaded.Title}: {Qualities.FindById(f.QualityId).Name}"
                : $"{loaded.Title}: no video file";
        });
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> PreviewOrganizeAsync(int id, MovieOrganizer organizer, CancellationToken ct) =>
        await organizer.PreviewAsync(id, ct) is { } preview ? Results.Ok(preview) : Results.NotFound();

    private static async Task<IResult> OrganizeAsync(int id, MovieOrganizeRequest? req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        var title = await db.Movies.Where(m => m.Id == id).Select(m => m.Title).FirstOrDefaultAsync(ct);
        if (title is null) return Results.NotFound();
        var renameFolder = req?.RenameFolder ?? false;
        var command = commands.Enqueue($"Organize: {title}", async (sp, token) =>
            await sp.GetRequiredService<MovieOrganizer>().OrganizeAsync(id, renameFolder, token));
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> PreviewBulkOrganizeAsync(BulkIdsRequest req, KrakarrDbContext db, MovieOrganizer organizer, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        return Results.Ok(await organizer.PreviewManyAsync(await ExistingIdsAsync(db, requested, ct), ct));
    }

    private static async Task<IResult> BulkOrganizeAsync(BulkMovieOrganizeRequest req, HttpContext http, KrakarrDbContext db, ICommandQueue commands,
        BackgroundTasks tasks, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var ids = await ExistingIdsAsync(db, requested, ct);
        if (ids.Count == 0) return Results.NotFound();

        var taskId = $"movies.organize.{Guid.NewGuid():N}";
        var cancel = tasks.Queue(taskId, "organize", $"Organize {ids.Count} movie(s)", link: null, MediaSubscriptions.GetUserId(http.User));
        var command = commands.Enqueue($"Organize: {ids.Count} movie(s)", async (sp, token) =>
        {
            if (cancel.IsCancellationRequested) return BackgroundTasks.CancelledMessage; // cancelled while queued
            tasks.Stage(taskId, "Renaming files…");
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, cancel);
                var result = await sp.GetRequiredService<MovieOrganizer>().OrganizeManyAsync(
                    ids, req.RenameFolder, looked => tasks.Report(taskId, 100.0 * looked / ids.Count), stop.Token);
                var message = result.Cancelled ? $"{BackgroundTasks.CancelledMessage}: {result.Summary}" : result.Summary;
                tasks.Complete(taskId, success: result.Organized > 0 || result.Problems.Count == 0, message, result.Cancelled);
                return message;
            }
            catch (Exception ex)
            {
                tasks.Complete(taskId, success: false, ex.Message);
                throw;
            }
        });
        return Results.Accepted(value: command);
    }

    /// <summary>The movies of a selection that exist, by title.</summary>
    private static Task<List<int>> ExistingIdsAsync(KrakarrDbContext db, IReadOnlyList<int> ids, CancellationToken ct) =>
        db.Movies.AsNoTracking().Where(m => ids.Contains(m.Id)).OrderBy(m => m.SortTitle).ThenBy(m => m.Id).Select(m => m.Id).ToListAsync(ct);

    private static async Task<IResult> SearchAsync(int id, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
        if (movie is null) return Results.NotFound();
        var command = commands.Enqueue($"Search: {movie.Title}", async (sp, token) => await sp.GetRequiredService<MovieService>().AutoSearchAsync(id, token));
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> ListReleasesAsync(int id, HttpRequest request, KrakarrDbContext db, MovieService movies, ReleaseLinks links, CancellationToken ct)
    {
        var movie = await db.Movies.Include(m => m.QualityProfile).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (movie is null) return Results.NotFound();
        if (SearchStream.Requested(request)) return SearchStream.Result(movies.SearchStreamAsync(movie, ct), links);

        var (decisions, errors, indexers) = await movies.SearchAsync(movie, ct);
        return Results.Ok(new
        {
            Releases = links.Hide(decisions.Select(ReleaseDecisionDto.From)),
            Errors = errors,
            Indexers = indexers,
        });
    }

    private static async Task<IResult> GrabReleaseAsync(int id, GrabMovieReleaseRequest req, KrakarrDbContext db, MovieService movies, ReleaseLinks links, CancellationToken ct)
    {
        var movie = await db.Movies.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (movie is null) return Results.NotFound();
        try
        {
            var download = await movies.GrabAsync(movie, links.Restore(req.Release), ct);
            return Results.Ok(download);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> DeleteMovieFileAsync(int id, bool? unmonitor, KrakarrDbContext db, ISettingsService settings, Krakarr.Core.Events.IEventHub eventHub, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        try
        {
            var bin = RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct));
            return await MovieFileDeletion.DeleteAsync(db, eventHub, mediaServers, bin, id, unmonitor == true, ct) ? Results.NoContent() : Results.NotFound();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> ListHistoryAsync([AsParameters] HistoryListFilter filter, [AsParameters] PageQuery page, [AsParameters] SortQuery order,
        KrakarrDbContext db, CancellationToken ct)
    {
        var (movieId, seriesId, eventType, q) = filter;
        var paging = page.Clamp(HistoryDefaultPageSize, HistoryMaxPageSize);
        var query = db.History.AsNoTracking();
        if (movieId is { } mid) query = query.Where(h => h.MovieId == mid);
        if (seriesId is { } sid) query = query.Where(h => h.SeriesId == sid);
        if (!string.IsNullOrWhiteSpace(eventType))
        {
            if (!Enum.TryParse<HistoryEventType>(eventType, ignoreCase: true, out var type) || !Enum.IsDefined(type) || int.TryParse(eventType, out _))
                return Results.Problem($"Unknown event type '{eventType}'", statusCode: StatusCodes.Status400BadRequest);
            query = query.Where(h => h.EventType == type);
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim().ToLowerInvariant();
            query = query.Where(h => h.SourceTitle.ToLower().Contains(term) || (h.Indexer != null && h.Indexer.ToLower().Contains(term)));
        }
        if (!HistorySort.TryApply(query, order.Sort, order.Desc, out var ordered))
            return Results.Problem(HistorySort.UnknownKeyMessage(order.Sort), statusCode: StatusCodes.Status400BadRequest);

        var total = await query.CountAsync(ct);
        var items = paging.Skip >= total ? [] : await ordered.Skip(paging.Skip).Take(paging.PageSize)
            .Select(h => new { h.Id, h.EventType, h.Date, h.SourceTitle, h.MovieId, h.SeriesId, h.Indexer, h.Message, h.QualityId })
            .ToListAsync(ct);
        return Results.Ok(new
        {
            Total = total,
            paging.Page,
            paging.PageSize,
            Items = items.Select(h => new
            {
                h.Id, h.EventType, h.Date, h.SourceTitle, h.MovieId, h.SeriesId, h.Indexer, h.Message,
                Quality = h.QualityId is { } qid ? Qualities.FindById(qid).Name : null,
            }),
        });
    }

    /// <summary>Removes a tracked movie (loaded with its file), and its folder when asked. Returns why not, or null when deleted.</summary>
    public static async Task<string?> DeleteAsync(KrakarrDbContext db, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, RecycleBin bin, Movie movie, bool deleteFiles, CancellationToken ct)
    {
        // Downloads still in progress (or finished but not imported) are useless once the title is gone: remove them
        // and their data first, so a failure leaves the title in place to retry.
        var id = movie.Id;
        if (await LibraryDownloadCleanup.RemovePendingAsync(db, engine, d => d.MovieId == id, ct) is { } downloadError)
            return $"{movie.Title}: {downloadError}";

        if (deleteFiles && Directory.Exists(movie.Path))
        {
            var roots = await db.RootFolders.AsNoTracking().Select(r => r.Path).ToListAsync(ct);
            if (LibraryPaths.DeleteFolderIfInsideRoot(roots, movie.Path, mediaServers, bin) is { } folderError)
                return folderError;
        }

        if (movie.MovieFile is { } file)
        {
            movie.MovieFileId = null;
            db.MovieFiles.Remove(file);
        }

        await db.Downloads.Where(d => d.MovieId == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.MovieId, (int?)null), ct);
        db.Movies.Remove(movie);
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>The columns a library grid row needs, read in one query.</summary>
    private sealed record ListRow(int Id, string Title, int Year, string? PosterUrl, bool Monitored, int? CollectionId, int? QualityId, double? ImdbRating, int? RottenTomatoes,
        bool IsAvailable);

    private static Dictionary<int, double> ActiveProgress(ITorrentEngine engine) =>
        engine.GetStatuses()
            .Where(s => s.MovieId is not null && !s.Imported)
            .GroupBy(s => s.MovieId!.Value)
            .ToDictionary(g => g.Key, g => g.Max(s => s.Progress));

    private static (IQueryable<Movie> Query, bool IsFiltered) FilterMovies(
        KrakarrDbContext db, LibraryListFilter filter, int? userId, IReadOnlyCollection<int> downloadingIds, DateOnly today)
    {
        IQueryable<Movie> query = db.Movies.AsNoTracking();
        // The library is the scope of the list, not a filter: LibraryTotal counts the library's titles.
        if (filter.Library is { } libraryId) query = query.Where(m => m.LibraryId == libraryId);
        var isFiltered = false;

        // Minimum IMDb rating (from OMDb): movies without a rating don't match.
        if (filter.MinRating is > 0 and var min)
        {
            query = query.Where(m => m.ImdbRating != null && m.ImdbRating >= min);
            isFiltered = true;
        }

        if (!string.IsNullOrWhiteSpace(filter.Q))
        {
            var term = filter.Q.Trim().ToLowerInvariant();
            query = query.Where(m => m.Title.ToLower().Contains(term) || (m.Collection != null && m.Collection.Name.ToLower().Contains(term)));
            isFiltered = true;
        }

        if (ApplyFilter(db, query, filter.Filter, userId, downloadingIds, today) is { } filtered)
        {
            query = filtered;
            isFiltered = true;
        }

        return (query, isFiltered);
    }

    /// <summary>The list filter (<c>filter</c> query parameter); null when it names none.</summary>
    private static IQueryable<Movie>? ApplyFilter(
        KrakarrDbContext db, IQueryable<Movie> query, string? filter, int? userId, IReadOnlyCollection<int> downloadingIds, DateOnly today) =>
        filter?.ToLowerInvariant() switch
        {
            "following" => userId is { } uid
                ? query.Where(m => db.MediaSubscriptions.Any(s => s.UserId == uid && s.MovieId == m.Id))
                : query.Where(_ => false),
            "missing" => query.Where(m => m.Monitored && m.MovieFileId == null).Where(MovieReleases.IsAvailableExpression(today)),
            // Monitored, but not out yet (below its minimum availability), so not searched for.
            "unreleased" => query.Where(m => m.Monitored && m.MovieFileId == null)
                .Where(MovieReleases.WithAvailability(today, (m, available) => !available)),
            "downloading" => downloadingIds.Count == 0
                ? query.Where(_ => false)
                : query.Where(m => downloadingIds.Contains(m.Id)),
            "downloaded" => query.Where(m => m.MovieFileId != null),
            "unmonitored" => query.Where(m => !m.Monitored),
            _ => null,
        };

    private static IOrderedQueryable<Movie> SortMovies(
        IQueryable<Movie> query, string? sort, bool desc, bool groupByCollection, IReadOnlyCollection<int> downloadingIds, DateOnly today)
    {
        if (groupByCollection) return SortByCollection(query);

        return sort?.ToLowerInvariant() switch
        {
            // Scores from OMDb; movies without one always go last.
            "imdb" => query.OrderBy(m => m.ImdbRating == null ? 1 : 0)
                .ThenByDirection(m => m.ImdbRating, desc).ThenByDirection(m => m.ImdbVotes, desc)
                .ThenBy(m => m.SortTitle).ThenBy(m => m.Id),
            "tomatoes" => query.OrderBy(m => m.RottenTomatoes == null ? 1 : 0)
                .ThenByDirection(m => m.RottenTomatoes, desc)
                .ThenBy(m => m.SortTitle).ThenBy(m => m.Id),
            // Unknown years (0) always go last, whatever the sort direction.
            "year" => query.OrderBy(m => m.Year == 0 ? 1 : 0)
                .ThenByDirection(m => m.Year, desc)
                .ThenBy(m => m.SortTitle).ThenBy(m => m.Id),
            "status" => query.OrderByDirection(StatusRank(downloadingIds, today), desc).ThenBy(m => m.SortTitle).ThenBy(m => m.Id),
            _ => query.OrderByDirection(m => m.SortTitle, desc).ThenByDirection(m => m.Id, desc),
        };
    }

    private static IOrderedQueryable<Movie> SortByCollection(IQueryable<Movie> query) =>
        query
            .OrderBy(m => m.CollectionId == null ? 1 : 0)
            .ThenBy(m => m.Collection != null ? m.Collection.SortName : string.Empty)
            .ThenBy(m => m.CollectionId)
            // Within a collection: by year, unknown years (0) last.
            .ThenBy(m => m.CollectionId != null && m.Year == 0 ? 1 : 0)
            .ThenBy(m => m.CollectionId != null ? m.Year : 0)
            .ThenBy(m => m.CollectionId != null ? m.Title : m.SortTitle)
            .ThenBy(m => m.Id);

    /// <summary>
    /// Status order: missing (0), not released yet (1), unmonitored (2), downloading (3), downloaded (4).
    /// The terms are mutually exclusive, so their sum is the rank (expression trees take no switch).
    /// </summary>
    private static Expression<Func<Movie, int>> StatusRank(IReadOnlyCollection<int> downloadingIds, DateOnly today)
    {
        if (downloadingIds.Count == 0)
        {
            return MovieReleases.WithAvailability(today, (m, available) =>
                (m.MovieFileId != null ? 4 : 0)
                + (m.MovieFileId == null && !m.Monitored ? 2 : 0)
                + (m.MovieFileId == null && m.Monitored && !available ? 1 : 0));
        }

        return StatusRankWithDownloads(downloadingIds, today);
    }

    private static Expression<Func<Movie, int>> StatusRankWithDownloads(IReadOnlyCollection<int> downloadingIds, DateOnly today) =>
        MovieReleases.WithAvailability(today, (m, available) =>
            (m.MovieFileId != null ? 4 : 0)
            + (m.MovieFileId == null && downloadingIds.Contains(m.Id) ? 3 : 0)
            + (m.MovieFileId == null && !downloadingIds.Contains(m.Id) && !m.Monitored ? 2 : 0)
            + (m.MovieFileId == null && !downloadingIds.Contains(m.Id) && m.Monitored && !available ? 1 : 0));

    private static async Task<List<MovieCollectionGroupDto>> LoadGroupsAsync(KrakarrDbContext db, IQueryable<Movie> filtered, CancellationToken ct)
    {
        var counts = await filtered
            .GroupBy(m => m.CollectionId)
            .Select(g => new { CollectionId = g.Key, Count = g.Count(), Downloaded = g.Count(m => m.MovieFileId != null) })
            .ToListAsync(ct);

        if (counts.Count == 0) return [];

        var byId = counts.Where(g => g.CollectionId is not null).ToDictionary(g => g.CollectionId!.Value);
        var result = new List<MovieCollectionGroupDto>(counts.Count);
        if (byId.Count > 0)
        {
            var ids = byId.Keys.ToList();
            var collections = await db.MovieCollections.AsNoTracking()
                .Where(c => ids.Contains(c.Id))
                .OrderBy(c => c.SortName).ThenBy(c => c.Id)
                .Select(c => new { c.Id, c.Name })
                .ToListAsync(ct);
            foreach (var c in collections)
            {
                var stats = byId[c.Id];
                result.Add(new MovieCollectionGroupDto($"c{c.Id}", c.Id, c.Name, stats.Count, stats.Downloaded));
            }
        }

        if (counts.FirstOrDefault(g => g.CollectionId is null) is { } other)
        {
            result.Add(new MovieCollectionGroupDto("other", null, "Other movies", other.Count, other.Downloaded));
        }

        return result;
    }

    private static async Task<string?> ReleaseRegionAsync(Krakarr.Data.ISettingsService settings, CancellationToken ct) =>
        MovieReleases.NormalizeRegion((await settings.GetAsync<Krakarr.Core.Configuration.MetadataSettings>(ct)).ReleaseRegion);

    private static ReleaseDateDto? ToDto(MovieReleaseDate? d) => d is null ? null : new ReleaseDateDto(d.Date, d.Country);

    internal static IReadOnlyList<MovieReleaseDto> ToReleases(IReadOnlyCollection<MovieReleaseDate> dates, string? region) =>
        MovieReleases.AllTypes
            .Select(t => new MovieReleaseDto(t, ToDto(MovieReleases.ForRegion(dates, t, region)), ToDto(MovieReleases.Earliest(dates, t))))
            .ToList();

    private static MovieDto ToDto(Movie m, IReadOnlyDictionary<int, double> progress, string? region, DateOnly today, IReadOnlyList<string>? wantedLanguages = null) => new()
    {
        Id = m.Id,
        TmdbId = m.TmdbId,
        ImdbId = m.ImdbId,
        Title = m.Title,
        OriginalTitle = m.OriginalTitle,
        Year = m.Year,
        // TMDB may have no overview (or none in the metadata language): fall back to OMDb's English plot.
        Overview = string.IsNullOrWhiteSpace(m.Overview) ? m.OmdbPlot : m.Overview,
        PosterUrl = m.PosterUrl,
        FanartUrl = m.FanartUrl,
        Runtime = m.Runtime,
        Status = MovieReleases.CurrentStatus(m, today),
        InCinemas = m.InCinemas,
        DigitalRelease = m.DigitalRelease,
        PhysicalRelease = m.PhysicalRelease,
        Releases = ToReleases(m.ReleaseDates, region),
        ReleaseRegion = region,
        MinimumAvailability = m.MinimumAvailability,
        IsAvailable = MovieReleases.IsAvailable(m, today),
        Monitored = m.Monitored,
        QualityProfileId = m.QualityProfileId,
        Languages = m.Languages,
        Path = m.Path,
        LibraryId = m.LibraryId,
        Added = m.Added,
        HasFile = m.MovieFile is not null,
        MovieFile = m.MovieFile is { } f
            ? new MovieFileDto(f.Id, f.RelativePath, f.Size, Qualities.FindById(f.QualityId).Name, f.ReleaseGroup, f.DateAdded,
                Krakarr.Media.Files.MediaInfoDto.From(f.MediaInfo, m.Runtime, f.SceneName, wantedLanguages))
            : null,
        DownloadProgress = progress.TryGetValue(m.Id, out var p) ? p : null,
        CollectionId = m.CollectionId,
        Omdb = OmdbInfo.From(m),
    };

    private static (string Query, int? Year) SplitYear(string term)
    {
        var t = term.Trim();
        var parts = t.Split(' ');
        if (parts.Length > 1 && int.TryParse(parts[^1].Trim('(', ')'), out var y) && y is > 1880 and < 2100)
        {
            return (string.Join(' ', parts[..^1]), y);
        }

        return (t, null);
    }
}
