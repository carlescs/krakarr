using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Jobs;
using Krakarr.Core.Metadata;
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

namespace Krakarr.Series;

/// <summary>What the series list reads from, bound with [AsParameters].</summary>
public sealed record SeriesListServices(HttpContext Http, KrakarrDbContext Db, ITorrentEngine Engine, TimeProvider Time);

public sealed record SeasonDto(int SeasonNumber, bool Monitored, int EpisodeCount, int EpisodeFileCount, int TotalEpisodeCount, long SizeOnDisk);

public sealed record SeriesDto
{
    public int Id { get; init; }
    public int? TmdbId { get; init; }
    public int? TvdbId { get; init; }
    public string? ImdbId { get; init; }
    public required string Title { get; init; }
    /// <summary>Title from the metadata source; differs from <see cref="Title"/> when the user edited it.</summary>
    public required string MetadataTitle { get; init; }
    public int Year { get; init; }
    public string? Overview { get; init; }
    public string? PosterUrl { get; init; }
    public string? FanartUrl { get; init; }
    public string? Network { get; init; }
    public int Runtime { get; init; }
    public SeriesStatus Status { get; init; }
    public bool Monitored { get; init; }
    public bool SeasonFolder { get; init; }
    public int QualityProfileId { get; init; }
    /// <summary>The series' own wanted audio languages; null = the global default (<c>GET /languages</c>).</summary>
    public IReadOnlyList<string>? Languages { get; init; }
    public required string Path { get; init; }
    /// <summary>Library the title is listed in (see <c>GET /libraries</c>).</summary>
    public int LibraryId { get; init; }
    /// <summary>The series' own episode numbering; <see cref="EpisodeNumbering.Library"/> follows the library.</summary>
    public EpisodeNumbering Numbering { get; init; }
    /// <summary>Whether absolute episode numbers ("Show - 05") map to this series, from <see cref="Numbering"/> or its library.</summary>
    public bool AbsoluteNumbering { get; init; }
    /// <summary>Whether episodes are listed and named by absolute number rather than season and episode.</summary>
    public bool ContinuousNumbering { get; init; }
    public DateTimeOffset Added { get; init; }
    /// <summary>Aired, monitored episodes plus any episode that has a file (Sonarr's definition).</summary>
    public int EpisodeCount { get; init; }
    public int EpisodeFileCount { get; init; }
    public long SizeOnDisk { get; init; }
    public DateOnly? NextAiring { get; init; }
    public int DownloadingCount { get; init; }
    public IReadOnlyList<SeasonDto> Seasons { get; init; } = [];
    /// <summary>Scores and facts from the ratings provider, as last stored; null when it hasn't been asked yet.</summary>
    public RatingsInfo? Omdb { get; init; }
}

/// <summary>Row of the library grid. Counts follow <see cref="SeriesDto"/> (regular seasons only).</summary>
public sealed record SeriesListItemDto(
    int Id, string Title, int Year, string? PosterUrl, SeriesStatus Status, bool Monitored,
    int EpisodeCount, int EpisodeFileCount, DateOnly? NextAiring, int DownloadingCount, string? Network,
    double? ImdbRating = null, int? RottenTomatoes = null);

/// <summary>One page of the series library list.</summary>
public sealed record SeriesListPageDto(
    IReadOnlyList<SeriesListItemDto> Items,
    int Page,
    int PageSize,
    int Total,
    int LibraryTotal);

public sealed record EpisodeFileDto(int Id, string RelativePath, long Size, string Quality, string? ReleaseGroup, DateTimeOffset DateAdded);

public sealed record EpisodeDto(
    int Id, int SeasonNumber, int EpisodeNumber, int? AbsoluteNumber, string? Title, string? Overview, DateOnly? AirDate, int Runtime,
    bool Monitored, bool HasAired, EpisodeFileDto? EpisodeFile, double? DownloadProgress, string? DownloadHash = null);

/// <param name="Languages">Wanted audio languages, most preferred first; null = use the global default.</param>
/// <param name="Title">New display title; null keeps the current one, blank restores the metadata title.</param>
/// <param name="LibraryId">Moves the series to this series library; null keeps it. The files stay where they are.</param>
/// <param name="Numbering">Episode numbering releases use for the series; null keeps it.</param>
/// <param name="ContinuousNumbering">List and name the episodes by absolute number; null keeps it. Existing files are renamed by organizing.</param>
public sealed record UpdateSeriesRequest(bool Monitored, int QualityProfileId, bool SeasonFolder, IReadOnlyList<string>? Languages = null, string? Title = null,
    int? LibraryId = null, EpisodeNumbering? Numbering = null, bool? ContinuousNumbering = null);
public sealed record MonitorRequest(bool Monitored);
/// <param name="Unmonitor">Also unmonitor the episodes of the deleted files, so searches don't fetch them again.</param>
public sealed record DeleteEpisodeFilesRequest(IReadOnlyList<int> Ids, bool Unmonitor = false);
/// <summary>A video file in the series folder that is not in the library (see <see cref="UntrackedEpisodeFile"/>).</summary>
/// <param name="Episodes">Episode codes its name maps to ("S01E08"), or null when it maps to none (<paramref name="Problem"/> says why).</param>
public sealed record UntrackedFileDto(string RelativePath, long Size, DateTimeOffset Modified, string Quality, string? Episodes, IReadOnlyList<int> EpisodeIds, string? Problem);
/// <param name="Paths">Paths relative to the series folder, as GET untrackedfiles lists them.</param>
public sealed record DeleteUntrackedFilesRequest(IReadOnlyList<string> Paths);
public sealed record SeriesSearchRequest(int? SeasonNumber, IReadOnlyList<int>? EpisodeIds);
public sealed record EpisodeReleaseDto(ReleaseInfo Release, string Quality, int QualityWeight, bool Approved, IReadOnlyList<string> Rejections, string? Episodes, bool SeasonPack, IReadOnlyList<string> Languages,
    IReadOnlyList<string> CustomFormats, int CustomFormatScore) : IReleaseRow<EpisodeReleaseDto>
{
    public EpisodeReleaseDto WithRelease(ReleaseInfo release) => this with { Release = release };

    public static EpisodeReleaseDto From(EpisodeDecision d) => new(d.Release, d.Quality.Name, d.Quality.Weight, d.Approved, d.Rejections,
        d.Episodes.Count > 0 ? SeriesService.Codes(d.Episodes) : null, d.IsSeasonPack, d.Languages,
        d.CustomFormats.Select(f => f.Name).ToList(), d.CustomFormatScore);
}
public sealed record GrabEpisodeReleaseRequest(ReleaseInfo Release);

public static class SeriesEndpoints
{
    public const int DefaultPageSize = 60;
    public const int MaxPageSize = 200;

    public static IEndpointRouteBuilder MapSeriesEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/series").WithTags("Series");

        group.MapGet("/", ListAsync);

        // Matching series ids in display order, for "Select all" and Shift+click range selection across pages.
        group.MapGet("/ids", ListIdsAsync);

        // Library import: scan a root folder for existing show folders, then import selected ones in place.
        group.MapGet("/import/scan", ScanImportAsync);
        group.MapPost("/import", ImportAsync);
        group.MapGet("/lookup", LookupAsync);
        group.MapPost("/", AddAsync);
        group.MapGet("/{id:int}", GetAsync);
        group.MapPut("/{id:int}", UpdateAsync);

        // Alternate titles: metadata and scene titles are read-only, the user's own can be replaced.
        group.MapGet("/{id:int}/titles", GetTitlesAsync);
        group.MapPut("/{id:int}/titles", UpdateTitlesAsync);
        group.MapDelete("/{id:int}", DeleteSeriesAsync);

        // Bulk actions on a multi-selection of the series table.
        group.MapPut("/bulk", BulkEditAsync);

        // Admins (RoleAccess): stop monitoring every finished series at once, from the series list menu.
        group.MapPost("/finished/unmonitor", UnmonitorFinishedAsync);
        group.MapPost("/bulk/search", BulkSearchAsync);
        group.MapPost("/bulk/refresh", BulkRefreshAsync);
        group.MapPost("/bulk/delete", BulkDeleteAsync);
        group.MapPost("/bulk/organize/preview", PreviewBulkOrganizeAsync);
        group.MapPost("/bulk/organize", BulkOrganizeAsync);
        group.MapGet("/{id:int}/episodes", ListEpisodesAsync);

        // Media info of one episode file, for the episode dialog (kept out of the episode list, which can be long).
        group.MapGet("/{id:int}/episodefiles/{fileId:int}/mediainfo", GetEpisodeFileMediaInfoAsync);

        // Video files in the series folder that no episode points at (upgrade leftovers, second copies), so they can be removed.
        group.MapGet("/{id:int}/untrackedfiles", ListUntrackedFilesAsync);

        // One file, its path relative to the series folder in the URL (as the listing gives it, each segment escaped).
        group.MapDelete("/{id:int}/untrackedfiles/{**path}", DeleteUntrackedFileAsync);
        group.MapPost("/{id:int}/untrackedfiles/bulk/delete", DeleteUntrackedFilesAsync);
        group.MapPut("/{id:int}/seasons/{season:int}", MonitorSeasonAsync);
        group.MapPost("/{id:int}/refresh", RefreshAsync);

        // Organize: rename/move existing files (and optionally the series folder) to match the naming settings.
        group.MapGet("/{id:int}/organize", PreviewOrganizeAsync);
        group.MapPost("/{id:int}/organize", OrganizeAsync);
        group.MapPost("/{id:int}/search", SearchAsync);

        // With "Accept: application/x-ndjson" the releases stream in as each indexer answers (SearchStream).
        group.MapGet("/{id:int}/releases", ListReleasesAsync);
        group.MapPost("/{id:int}/releases/grab", GrabReleaseAsync);
        app.MapPut("/api/v1/episodes/{id:int}", MonitorEpisodeAsync).WithTags("Series");
        app.MapDelete("/api/v1/episodefiles/{id:int}", DeleteEpisodeFileAsync).WithTags("Series");
        app.MapPost("/api/v1/episodefiles/bulk/delete", DeleteEpisodeFilesAsync).WithTags("Series");

        app.MapSeriesDiscoveryEndpoints();
        return app;
    }

    private static async Task<SeriesListPageDto> ListAsync([AsParameters] PageQuery page, [AsParameters] LibraryListFilter filter, [AsParameters] SortQuery order,
        [AsParameters] SeriesListServices services, CancellationToken ct)
    {
        var (http, db, engine, time) = services;
        var paging = page.Clamp(DefaultPageSize, MaxPageSize);
        var today = Today(time);
        var userId = MediaSubscriptions.GetUserId(http.User);

        var (filtered, isFiltered) = FilterSeries(db, filter, userId, today);
        var total = await filtered.CountAsync(ct);
        var library = filter.Library;
        var libraryTotal = isFiltered ? await db.Series.CountAsync(s => library == null || s.LibraryId == library, ct) : total;

        IReadOnlyList<SeriesListItemDto> items;
        if (paging.Skip >= total)
        {
            items = [];
        }
        else
        {
            var downloading = DownloadingBySeries(engine);
            var sortKey = order.Sort?.ToLowerInvariant();
            if (sortKey is "episodes" or "nextairing")
            {
                var rows = await SortSeriesByEpisodeStats(filtered, sortKey, order.Desc == true, today)
                    .Skip(paging.Skip).Take(paging.PageSize)
                    .ToListAsync(ct);
                items = rows.Select(s => new SeriesListItemDto(
                    s.Id, s.Title, s.Year, s.PosterUrl, s.Status, s.Monitored,
                    s.EpisodeCount, s.EpisodeFileCount, s.NextAiring, downloading.GetValueOrDefault(s.Id), s.Network, s.ImdbRating, s.RottenTomatoes)).ToList();
            }
            else
            {
                var list = await SortSeries(filtered, sortKey, order.Desc == true)
                    .Skip(paging.Skip).Take(paging.PageSize)
                    .Select(s => new { s.Id, s.Title, s.Year, s.PosterUrl, s.Status, s.Monitored, s.Network, s.ImdbRating, s.RottenTomatoes })
                    .ToListAsync(ct);
                var pageIds = list.Select(s => s.Id).ToList();
                // Aggregate episode counts in SQL for only the shows on this page.
                var counts = pageIds.Count == 0
                    ? new Dictionary<int, SeriesEpisodeStats>()
                    : await db.Episodes.AsNoTracking()
                        .Where(e => e.SeasonNumber > 0 && pageIds.Contains(e.SeriesId))
                        .GroupBy(e => e.SeriesId)
                        .Select(g => new SeriesEpisodeStats(
                            g.Key,
                            g.Count(e => e.EpisodeFileId != null || (e.Monitored && e.AirDate != null && e.AirDate <= today)),
                            g.Count(e => e.EpisodeFileId != null),
                            g.Where(e => e.AirDate > today).Min(e => e.AirDate)))
                        .ToDictionaryAsync(x => x.SeriesId, ct);
                items = list.Select(s =>
                {
                    var c = counts.GetValueOrDefault(s.Id);
                    return new SeriesListItemDto(
                        s.Id, s.Title, s.Year, s.PosterUrl, s.Status, s.Monitored,
                        c?.EpisodeCount ?? 0, c?.EpisodeFileCount ?? 0, c?.NextAiring, downloading.GetValueOrDefault(s.Id), s.Network, s.ImdbRating, s.RottenTomatoes);
                }).ToList();
            }
        }

        return new SeriesListPageDto(items, paging.Page, paging.PageSize, total, libraryTotal);
    }

    private static async Task<List<int>> ListIdsAsync([AsParameters] LibraryListFilter filter, [AsParameters] SortQuery order,
        HttpContext http, KrakarrDbContext db, TimeProvider time, CancellationToken ct)
    {
        var today = Today(time);
        var userId = MediaSubscriptions.GetUserId(http.User);
        var (filtered, _) = FilterSeries(db, filter, userId, today);
        var sortKey = order.Sort?.ToLowerInvariant();
        if (sortKey is "episodes" or "nextairing")
        {
            return await SortSeriesByEpisodeStats(filtered, sortKey, order.Desc == true, today)
                .Select(s => s.Id)
                .Take(BulkLimits.MaxIds)
                .ToListAsync(ct);
        }

        return await SortSeries(filtered, sortKey, order.Desc == true)
            .Select(s => s.Id)
            .Take(BulkLimits.MaxIds)
            .ToListAsync(ct);
    }

    private static async Task<IResult> ScanImportAsync(int rootFolderId, KrakarrDbContext db, LibraryImport.SeriesLibraryImport import, CancellationToken ct)
    {
        var root = await db.RootFolders.AsNoTracking().FirstOrDefaultAsync(r => r.Id == rootFolderId && r.MediaType == MediaType.Series, ct);
        if (root is null) return Results.NotFound();
        if (!Directory.Exists(root.Path)) return Results.Problem($"Root folder {root.Path} is not accessible", statusCode: 400);
        return Results.Ok(await import.ScanAsync(root, ct));
    }

    private static async Task<IResult> ImportAsync(List<LibraryImport.SeriesImportItem> items, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        if (items.Count == 0) return Results.Problem("Nothing to import", statusCode: 400);
        var roots = await db.RootFolders.AsNoTracking().Where(r => r.MediaType == MediaType.Series).Select(r => r.Path).ToListAsync(ct);
        var invalid = items.Where(i => !roots.Any(r => Krakarr.Media.Files.MediaFolder.IsDirectChild(r, i.Path)) || !Directory.Exists(i.Path)).ToList();
        if (invalid.Count > 0)
        {
            return Results.Problem($"Not a folder inside a series root folder: {string.Join(", ", invalid.Select(i => i.Path))}", statusCode: 400);
        }

        var command = commands.Enqueue($"Library import ({items.Count} series)", async (sp, token) =>
        {
            var import = sp.GetRequiredService<LibraryImport.SeriesLibraryImport>();
            var importDb = sp.GetRequiredService<KrakarrDbContext>();
            var lines = new List<string>();
            foreach (var item in items)
            {
                importDb.ChangeTracker.Clear();
                try
                {
                    var imported = await import.ImportAsync(item, token);
                    lines.Add(imported.Summary);
                    if (item.SearchForMissing && item.Monitor != MonitorMode.None)
                    {
                        lines.Add(await sp.GetRequiredService<SeriesService>().AutoSearchAsync(imported.Id, null, null, token));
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

    private static async Task<IResult> LookupAsync(string term, ISeriesMetadata metadata, KrakarrDbContext db, CancellationToken ct)
    {
        try
        {
            var results = await metadata.SearchAsync(term, ct);
            var tmdbIds = results.Where(r => r.TmdbId is not null).Select(r => r.TmdbId).ToList();
            var tvdbIds = results.Where(r => r.TvdbId is not null).Select(r => r.TvdbId).ToList();
            var existing = await db.Series.AsNoTracking()
                .Where(s => tmdbIds.Contains(s.TmdbId) || tvdbIds.Contains(s.TvdbId))
                .Select(s => new { s.Id, s.TmdbId, s.TvdbId })
                .ToListAsync(ct);
            return Results.Ok(results.Select(r => r with
            {
                SeriesId = existing.FirstOrDefault(s => (r.TmdbId is not null && s.TmdbId == r.TmdbId) || (r.TvdbId is not null && s.TvdbId == r.TvdbId))?.Id,
            }));
        }
        catch (MetadataException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> AddAsync(AddSeriesRequest req, HttpContext http, SeriesService service, KrakarrDbContext db, ICommandQueue commands,
        TimeProvider time, CancellationToken ct)
    {
        try
        {
            var series = await service.AddAsync(req, ct);
            await MediaSubscriptions.FollowAsAdderAsync(db, http.User, MediaType.Series, series.Id, ct);
            if (req.SearchForMissing && req.Monitor != MonitorMode.None)
            {
                var id = series.Id;
                commands.Enqueue($"Search: {series.Title}", async (sp, token) => await sp.GetRequiredService<SeriesService>().AutoSearchAsync(id, null, null, token));
            }

            return Results.Created($"/api/v1/series/{series.Id}", ToDto(series, Today(time), new Dictionary<int, int>()));
        }
        catch (Exception ex) when (ex is InvalidOperationException or MetadataException)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> GetAsync(int id, SeriesService service, ITorrentEngine engine, TimeProvider time, CancellationToken ct) =>
        await service.LoadAsync(id, ct) is { } s ? Results.Ok(ToDto(s, Today(time), DownloadingBySeries(engine))) : Results.NotFound();

    private static async Task<IResult> UpdateAsync(int id, UpdateSeriesRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        var series = await db.Series.FindAsync([id], ct);
        if (series is null) return Results.NotFound();
        if (!await db.QualityProfiles.AnyAsync(p => p.Id == req.QualityProfileId, ct))
            return Results.Problem("Quality profile does not exist", statusCode: 400);
        series.Monitored = req.Monitored;
        series.QualityProfileId = req.QualityProfileId;
        series.SeasonFolder = req.SeasonFolder;
        series.Languages = req.Languages is null ? null : MediaLanguages.Clean(req.Languages);
        if (req.LibraryId is { } libraryId && libraryId != series.LibraryId)
        {
            if (!await db.LibraryHoldsAsync(libraryId, MediaType.Series, ct))
                return Results.Problem("Library does not exist", statusCode: 400);
            series.LibraryId = libraryId;
        }

        if (req.Numbering is { } numbering && !Enum.IsDefined(numbering)) return Results.Problem("Unknown episode numbering", statusCode: 400);
        await ApplyNumberingAsync(series, req, db, ct);

        if (req.Title is { } title)
        {
            if (title.Trim().Length > SeriesService.MaxTitleLength) return Results.Problem($"Title must be at most {SeriesService.MaxTitleLength} characters", statusCode: 400);
            SeriesService.SetTitle(series, title);
        }

        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>Sets the numbering the request names; what it leaves out stays. Does not save.</summary>
    private static async Task ApplyNumberingAsync(Core.Domain.Series series, UpdateSeriesRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        series.Numbering = req.Numbering ?? series.Numbering;
        if (req.ContinuousNumbering is not { } continuous || continuous == series.ContinuousNumbering) return;
        if (continuous) await SeriesService.EnsureAbsoluteNumbersAsync(db, series.Id, ct);
        series.ContinuousNumbering = continuous;
    }

    private static async Task<IResult> GetTitlesAsync(int id, KrakarrDbContext db, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return Results.NotFound();
        var titles = await db.AlternateTitles.AsNoTracking().Where(t => t.SeriesId == id).ToListAsync(ct);
        return Results.Ok(Media.Parsing.AlternateTitles.ToDtos(titles));
    }

    private static async Task<IResult> UpdateTitlesAsync(int id, UpdateAlternateTitlesRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        var series = await db.Series.Include(s => s.AlternateTitles).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return Results.NotFound();
        var (removed, error) = Media.Parsing.AlternateTitles.SetUserTitles(
            series.AlternateTitles, req.Titles, [series.Title, series.MetadataTitle], SeriesService.NormalizeTitle);
        if (error is not null) return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
        db.AlternateTitles.RemoveRange(removed);
        await db.SaveChangesAsync(ct);
        return Results.Ok(Media.Parsing.AlternateTitles.ToDtos(series.AlternateTitles));
    }

    private static async Task<IResult> DeleteSeriesAsync(int id, bool? deleteFiles, KrakarrDbContext db, ISettingsService settings, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return Results.NotFound();
        return await DeleteAsync(db, engine, mediaServers, RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct)), series, deleteFiles == true, ct) is { } error
            ? Results.Problem(error, statusCode: StatusCodes.Status400BadRequest)
            : Results.NoContent();
    }

    private static async Task<IResult> BulkEditAsync(BulkEditRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        var (ids, error) = await LibraryBulkOperations.ValidateBulkEditAsync(db, req, MediaType.Series, ct);
        if (error is not null) return Results.Problem(error, statusCode: 400);
        var affected = await db.Series.Where(x => ids!.Contains(x.Id)).ExecuteUpdateAsync(s =>
        {
            if (req.Monitored is { } monitored) s.SetProperty(x => x.Monitored, monitored);
            if (req.QualityProfileId is { } qualityProfileId) s.SetProperty(x => x.QualityProfileId, qualityProfileId);
            if (req.LibraryId is { } libraryId) s.SetProperty(x => x.LibraryId, libraryId);
        }, ct);
        return Results.Ok(new BulkResult(affected, []));
    }

    private static async Task<IResult> UnmonitorFinishedAsync(KrakarrDbContext db, TimeProvider time, CancellationToken ct)
    {
        var affected = await db.Series.Where(s => s.Monitored).Where(FinishedSeries.Predicate(Today(time)))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Monitored, false), ct);
        return Results.Ok(new BulkResult(affected, []));
    }

    private static async Task<IResult> BulkSearchAsync(BulkIdsRequest req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var ids = await ExistingIdsAsync(db, requested, ct);
        if (ids.Count == 0) return Results.NotFound();
        var command = LibraryBulkOperations.EnqueueBulkSearch(
            commands,
            $"Search missing: {ids.Count} series",
            ids,
            async (sp, id, token) =>
            {
                await sp.GetRequiredService<SeriesService>().AutoSearchAsync(id, null, null, token);
                return false;
            },
            (searched, _) => $"Searched {searched} series");
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> BulkRefreshAsync(BulkIdsRequest req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var ids = await ExistingIdsAsync(db, requested, ct);
        if (ids.Count == 0) return Results.NotFound();
        var command = commands.Enqueue($"Refresh: {ids.Count} series", (sp, token) => RefreshManyAsync(sp, ids, token));
        return Results.Accepted(value: command);
    }

    private static Task<string?> RefreshManyAsync(IServiceProvider sp, List<int> ids, CancellationToken token) =>
        LibraryBulkOperations.RefreshManyAsync(sp, ids, new BulkRefresh<Core.Domain.Series>(
            LoadItem: (s, _, id, ct) => s.GetRequiredService<SeriesService>().LoadAsync(id, ct),
            Refresh: (s, series, ct) => s.GetRequiredService<SeriesService>().RefreshAsync(series, ct),
            RescanDisk: (s, series, ct) => s.GetRequiredService<SeriesService>().RescanDiskAsync(series, ct),
            ItemLabel: "series"), token);

    private static async Task<IResult> BulkDeleteAsync(BulkDeleteRequest req, KrakarrDbContext db, ISettingsService settings, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } ids) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var bin = RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct));
        var result = await LibraryBulkOperations.DeleteManyAsync(
            db,
            ids,
            (id, token) => db.Series.FirstOrDefaultAsync(x => x.Id == id, token),
            (series, token) => DeleteAsync(db, engine, mediaServers, bin, series, req.DeleteFiles, token),
            ct);
        return Results.Ok(result);
    }

    private static async Task<IEnumerable<EpisodeDto>> ListEpisodesAsync(int id, KrakarrDbContext db, ITorrentEngine engine, TimeProvider time, CancellationToken ct)
    {
        var episodes = await db.Episodes.AsNoTracking().Include(e => e.EpisodeFile).Where(e => e.SeriesId == id)
            .OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).ToListAsync(ct);
        var progress = await EpisodeProgressAsync(db, engine, id, ct);
        var today = Today(time);
        return episodes.Select(e => new EpisodeDto(
            e.Id, e.SeasonNumber, e.EpisodeNumber, e.AbsoluteNumber, e.Title, e.Overview, e.AirDate, e.Runtime, e.Monitored, e.HasAired(today),
            e.EpisodeFile is { } f ? new EpisodeFileDto(f.Id, f.RelativePath, f.Size, Qualities.FindById(f.QualityId).Name, f.ReleaseGroup, f.DateAdded) : null,
            progress.TryGetValue(e.Id, out var p) ? p.Progress : null,
            progress.ContainsKey(e.Id) ? p.Hash : null));
    }

    private static async Task<IResult> GetEpisodeFileMediaInfoAsync(int id, int fileId, KrakarrDbContext db, ISettingsService settings, CancellationToken ct)
    {
        var file = await db.EpisodeFiles.AsNoTracking().Where(f => f.Id == fileId && f.SeriesId == id)
            .Select(f => new { f.MediaInfo, f.SceneName }).FirstOrDefaultAsync(ct);
        if (file is null) return Results.NotFound();
        var series = await db.Series.AsNoTracking().Where(s => s.Id == id).Select(s => new { s.Runtime, s.Languages }).FirstAsync(ct);
        var runtimes = await db.Episodes.AsNoTracking().Where(e => e.EpisodeFileId == fileId).Select(e => e.Runtime).ToListAsync(ct);
        var wanted = (await settings.GetAsync<LanguageSettings>(ct)).For(series.Languages);
        return Results.Ok(MediaInfoDto.From(file.MediaInfo, runtimes.Sum(r => r > 0 ? r : series.Runtime), file.SceneName, wanted));
    }

    private static async Task<IResult> ListUntrackedFilesAsync(int id, KrakarrDbContext db, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().Include(s => s.Episodes).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return Results.NotFound();
        var files = await UntrackedEpisodeFiles.ListAsync(db, series, ct);
        return Results.Ok(files.Select(f => new UntrackedFileDto(f.RelativePath, f.Size, f.Modified, f.Quality.Name,
            f.Episodes is { Count: > 0 } e ? SeriesService.Codes(e) : null, f.Episodes?.Select(x => x.Id).ToList() ?? [], f.Problem)).ToList());
    }

    private static async Task<IResult> DeleteUntrackedFileAsync(int id, string path, KrakarrDbContext db, ISettingsService settings,
        Krakarr.Core.Events.IEventHub eventHub, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().Include(s => s.Episodes).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return Results.NotFound();
        var bin = RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct));
        var result = await UntrackedEpisodeFiles.DeleteAsync(db, eventHub, mediaServers, bin, series, [path], ct);
        if (result.NotFound.Count > 0) return Results.NotFound();
        if (result.Errors.Count > 0) return Results.Problem(result.Errors[0], statusCode: StatusCodes.Status400BadRequest);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteUntrackedFilesAsync(int id, DeleteUntrackedFilesRequest req, KrakarrDbContext db, ISettingsService settings,
        Krakarr.Core.Events.IEventHub eventHub, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        if (req.Paths is not { Count: > 0 and <= BulkLimits.MaxIds }) return Results.Problem("Select between 1 and " + BulkLimits.MaxIds + " files.", statusCode: 400);
        var series = await db.Series.AsNoTracking().Include(s => s.Episodes).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return Results.NotFound();
        var bin = RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct));
        var result = await UntrackedEpisodeFiles.DeleteAsync(db, eventHub, mediaServers, bin, series, req.Paths, ct);
        return Results.Ok(new BulkResult(result.Deleted,
            [.. result.NotFound.Select(p => $"{p}: not an untracked video file of this series"), .. result.Errors]));
    }

    private static async Task<IResult> MonitorSeasonAsync(int id, int season, MonitorRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        var row = await db.Seasons.FirstOrDefaultAsync(s => s.SeriesId == id && s.SeasonNumber == season, ct);
        if (row is null) return Results.NotFound();
        row.Monitored = req.Monitored;
        await db.Episodes.Where(e => e.SeriesId == id && e.SeasonNumber == season)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Monitored, req.Monitored), ct);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RefreshAsync(int id, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return Results.NotFound();
        var command = commands.Enqueue($"Refresh: {series.Title}", async (sp, token) =>
        {
            var service = sp.GetRequiredService<SeriesService>();
            var loaded = await service.LoadAsync(id, token) ?? throw new KeyNotFoundException();
            await service.RefreshAsync(loaded, token);
            return $"{loaded.Title}: {loaded.Episodes.Count} episodes";
        });
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> PreviewOrganizeAsync(int id, SeriesOrganizer organizer, CancellationToken ct) =>
        await organizer.PreviewAsync(id, ct) is { } preview ? Results.Ok(preview) : Results.NotFound();

    private static async Task<IResult> OrganizeAsync(int id, OrganizeRequest? req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return Results.NotFound();
        var renameFolder = req?.RenameFolder ?? false;
        var command = commands.Enqueue($"Organize: {series.Title}", async (sp, token) =>
            await sp.GetRequiredService<SeriesOrganizer>().OrganizeAsync(id, renameFolder, token));
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> PreviewBulkOrganizeAsync(BulkIdsRequest req, KrakarrDbContext db, SeriesOrganizer organizer, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        return Results.Ok(await organizer.PreviewManyAsync(await ExistingIdsAsync(db, requested, ct), ct));
    }

    private static async Task<IResult> BulkOrganizeAsync(BulkOrganizeRequest req, HttpContext http, KrakarrDbContext db, ICommandQueue commands,
        BackgroundTasks tasks, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var ids = await ExistingIdsAsync(db, requested, ct);
        if (ids.Count == 0) return Results.NotFound();
        return Results.Accepted(value: LibraryOrganizer.Enqueue<SeriesOrganizer>(
            commands, tasks, $"{ids.Count} series", ids, req.RenameFolder, MediaSubscriptions.GetUserId(http.User)));
    }

    /// <summary>The series of a selection that exist, by title.</summary>
    private static Task<List<int>> ExistingIdsAsync(KrakarrDbContext db, IReadOnlyList<int> ids, CancellationToken ct) =>
        db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).OrderBy(s => s.SortTitle).ThenBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);

    private static async Task<IResult> SearchAsync(int id, SeriesSearchRequest? req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return Results.NotFound();
        var label = req switch
        {
            { EpisodeIds.Count: > 0 } => "episode",
            { SeasonNumber: { } n } => $"season {n}",
            _ => "missing",
        };
        var command = commands.Enqueue($"Search {label}: {series.Title}", async (sp, token) =>
            await sp.GetRequiredService<SeriesService>().AutoSearchAsync(id, req?.SeasonNumber, req?.EpisodeIds, token));
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> ListReleasesAsync(int id, int? season, int? episodeId, HttpRequest request, SeriesService service, ReleaseLinks links, CancellationToken ct)
    {
        var series = await service.LoadAsync(id, ct);
        if (series is null) return Results.NotFound();
        var episode = episodeId is { } eid ? series.Episodes.FirstOrDefault(e => e.Id == eid) : null;
        if (episodeId is not null && episode is null) return Results.NotFound();
        if (episode is null && season is null) return Results.Problem("Specify a season or an episode", statusCode: 400);

        if (SearchStream.Requested(request)) return SearchStream.Result(service.SearchStreamAsync(series, season, episode, ct), links);

        var (decisions, errors, indexers) = await service.SearchAsync(series, season, episode, requireMonitored: false, ct);
        return Results.Ok(new
        {
            Releases = links.Hide(decisions.Select(EpisodeReleaseDto.From)),
            Errors = errors,
            Indexers = indexers,
        });
    }

    private static async Task<IResult> GrabReleaseAsync(int id, GrabEpisodeReleaseRequest req, SeriesService service, ReleaseLinks links, TimeProvider time, CancellationToken ct)
    {
        var series = await service.LoadAsync(id, ct);
        if (series is null) return Results.NotFound();
        var decision = EpisodeDecisionEngine.Evaluate(series, series.QualityProfile!, req.Release, null, false, Today(time));
        if (decision.Episodes.Count == 0)
        {
            return Results.Problem($"Cannot map release to episodes: {string.Join("; ", decision.Rejections)}", statusCode: 400);
        }

        try
        {
            return Results.Ok(await service.GrabAsync(series, links.Restore(req.Release), decision.Episodes, ct));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> MonitorEpisodeAsync(int id, MonitorRequest req, KrakarrDbContext db, CancellationToken ct)
    {
        var updated = await db.Episodes.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Monitored, req.Monitored), ct);
        return updated > 0 ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> DeleteEpisodeFileAsync(int id, bool? unmonitor, KrakarrDbContext db, ISettingsService settings, Krakarr.Core.Events.IEventHub eventHub, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        var bin = RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct));
        var result = await EpisodeFileDeletion.DeleteAsync(db, eventHub, mediaServers, bin, [id], unmonitor == true, ct);
        if (result.Errors.Count > 0) return Results.Problem(result.Errors[0], statusCode: StatusCodes.Status400BadRequest);
        return result.Affected > 0 ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> DeleteEpisodeFilesAsync(DeleteEpisodeFilesRequest req, KrakarrDbContext db, ISettingsService settings, Krakarr.Core.Events.IEventHub eventHub, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } ids) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
        var bin = RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct));
        return Results.Ok(await EpisodeFileDeletion.DeleteAsync(db, eventHub, mediaServers, bin, ids.ToList(), req.Unmonitor, ct));
    }

    /// <summary>Removes a tracked series, and its folder when asked. Returns why not, or null when deleted.</summary>
    private static async Task<string?> DeleteAsync(KrakarrDbContext db, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, RecycleBin bin, Krakarr.Core.Domain.Series series, bool deleteFiles, CancellationToken ct)
    {
        // Downloads still in progress (or finished but not imported) are useless once the title is gone: remove them
        // and their data first, so a failure leaves the title in place to retry.
        var id = series.Id;
        if (await LibraryDownloadCleanup.RemovePendingAsync(db, engine, d => d.SeriesId == id, ct) is { } downloadError)
            return $"{series.Title}: {downloadError}";

        if (deleteFiles && Directory.Exists(series.Path))
        {
            var roots = await db.RootFolders.AsNoTracking().Select(r => r.Path).ToListAsync(ct);
            if (LibraryPaths.DeleteFolderIfInsideRoot(roots, series.Path, mediaServers, bin) is { } folderError)
                return folderError;
        }

        await db.Downloads.Where(d => d.SeriesId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.SeriesId, (int?)null).SetProperty(d => d.EpisodeIds, new List<int>()), ct);
        await db.Episodes.Where(e => e.SeriesId == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.EpisodeFileId, (int?)null), ct);
        db.Series.Remove(series);
        await db.SaveChangesAsync(ct);
        return null;
    }

    private static DateOnly Today(TimeProvider time) => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    private static Dictionary<int, int> DownloadingBySeries(ITorrentEngine engine) =>
        engine.GetStatuses().Where(s => s.SeriesId is not null && !s.Imported)
            .GroupBy(s => s.SeriesId!.Value).ToDictionary(g => g.Key, g => g.Count());

    private sealed record SeriesEpisodeStats(int SeriesId, int EpisodeCount, int EpisodeFileCount, DateOnly? NextAiring);

    private sealed record SeriesWithEpisodeStats
    {
        public int Id { get; init; }
        public required string Title { get; init; }
        public required string SortTitle { get; init; }
        public int Year { get; init; }
        public string? PosterUrl { get; init; }
        public SeriesStatus Status { get; init; }
        public bool Monitored { get; init; }
        public string? Network { get; init; }
        public double? ImdbRating { get; init; }
        public int? RottenTomatoes { get; init; }
        public int EpisodeCount { get; init; }
        public int EpisodeFileCount { get; init; }
        public DateOnly? NextAiring { get; init; }
    }

    private static (IQueryable<Core.Domain.Series> Query, bool IsFiltered) FilterSeries(
        KrakarrDbContext db, LibraryListFilter filter, int? userId, DateOnly today)
    {
        IQueryable<Core.Domain.Series> query = db.Series.AsNoTracking();
        // The library is the scope of the list, not a filter: LibraryTotal counts the library's titles.
        if (filter.Library is { } libraryId) query = query.Where(s => s.LibraryId == libraryId);
        var isFiltered = false;

        // Minimum IMDb rating (from the ratings provider): shows without a rating don't match.
        if (filter.MinRating is > 0 and var min)
        {
            query = query.Where(s => s.ImdbRating != null && s.ImdbRating >= min);
            isFiltered = true;
        }

        if (!string.IsNullOrWhiteSpace(filter.Q))
        {
            var term = filter.Q.Trim().ToLowerInvariant();
            // The network matches too, so "netflix" lists the Netflix shows.
            query = query.Where(s => s.Title.ToLower().Contains(term) || (s.Network != null && s.Network.ToLower().Contains(term)));
            isFiltered = true;
        }

        if (ApplyFilter(db, query, filter.Filter, userId, today) is { } filtered)
        {
            query = filtered;
            isFiltered = true;
        }

        return (query, isFiltered);
    }

    /// <summary>The list filter (<c>filter</c> query parameter); null when it names none.</summary>
    private static IQueryable<Core.Domain.Series>? ApplyFilter(
        KrakarrDbContext db, IQueryable<Core.Domain.Series> query, string? filter, int? userId, DateOnly today) =>
        filter?.ToLowerInvariant() switch
        {
            "following" => userId is { } uid
                ? query.Where(s => db.MediaSubscriptions.Any(sub => sub.UserId == uid && sub.SeriesId == s.Id))
                : query.Where(_ => false),
            "missing" => query.Where(s => s.Monitored && s.Episodes.Any(e => e.SeasonNumber > 0 && e.EpisodeFileId == null && e.Monitored && e.AirDate != null && e.AirDate <= today)),
            "continuing" => query.Where(s => s.Status != SeriesStatus.Ended),
            "ended" => query.Where(s => s.Status == SeriesStatus.Ended),
            "unmonitored" => query.Where(s => !s.Monitored),
            _ => null,
        };

    // Ordering by a bool puts false first: "unknown last" is ordering by "is unknown".
    private static IOrderedQueryable<Core.Domain.Series> SortSeries(IQueryable<Core.Domain.Series> query, string? sort, bool desc) =>
        sort switch
        {
            // Scores from the ratings provider; shows without one always go last.
            "imdb" => query.OrderBy(s => s.ImdbRating == null)
                .ThenByDirection(s => s.ImdbRating, desc).ThenByDirection(s => s.ImdbVotes, desc)
                .ThenBy(s => s.SortTitle).ThenBy(s => s.Id),
            "tomatoes" => query.OrderBy(s => s.RottenTomatoes == null)
                .ThenByDirection(s => s.RottenTomatoes, desc)
                .ThenBy(s => s.SortTitle).ThenBy(s => s.Id),
            "year" => query.OrderBy(s => s.Year == 0)
                .ThenByDirection(s => s.Year, desc)
                .ThenBy(s => s.SortTitle).ThenBy(s => s.Id),
            // Shows without a network always go last.
            "network" => query.OrderBy(s => s.Network == null)
                .ThenByDirection(s => s.Network, desc)
                .ThenBy(s => s.SortTitle).ThenBy(s => s.Id),
            "status" => query.OrderByDirection(s => s.Status == SeriesStatus.Ended, desc)
                .ThenBy(s => s.SortTitle).ThenBy(s => s.Id),
            _ => query.OrderByDirection(s => s.SortTitle, desc).ThenByDirection(s => s.Id, desc),
        };

    private static IOrderedQueryable<SeriesWithEpisodeStats> SortSeriesByEpisodeStats(
        IQueryable<Core.Domain.Series> query, string sort, bool desc, DateOnly today)
    {
        var projected = WithEpisodeStats(query, today);
        var ordered = sort == "episodes"
            ? projected.OrderByDirection(x => x.EpisodeCount == 0 ? 0.0 : (double)x.EpisodeFileCount / x.EpisodeCount, desc)
            // nextAiring: shows with no upcoming episode always go last.
            : projected.OrderBy(x => x.NextAiring == null).ThenByDirection(x => x.NextAiring, desc);
        return ordered.ThenBy(x => x.SortTitle).ThenBy(x => x.Id);
    }

    private static IQueryable<SeriesWithEpisodeStats> WithEpisodeStats(IQueryable<Core.Domain.Series> query, DateOnly today) =>
        query.Select(s => new SeriesWithEpisodeStats
        {
            Id = s.Id,
            Title = s.Title,
            SortTitle = s.SortTitle,
            Year = s.Year,
            PosterUrl = s.PosterUrl,
            Status = s.Status,
            Monitored = s.Monitored,
            Network = s.Network,
            ImdbRating = s.ImdbRating,
            RottenTomatoes = s.RottenTomatoes,
            EpisodeCount = s.Episodes.Count(e => e.SeasonNumber > 0 && (e.EpisodeFileId != null || (e.Monitored && e.AirDate != null && e.AirDate <= today))),
            EpisodeFileCount = s.Episodes.Count(e => e.SeasonNumber > 0 && e.EpisodeFileId != null),
            NextAiring = s.Episodes.Where(e => e.SeasonNumber > 0 && e.AirDate > today).Min(e => e.AirDate),
        });

    /// <summary>Per episode being downloaded: the progress of its furthest torrent and that torrent's hash (links to the downloads page).</summary>
    private static async Task<Dictionary<int, (double Progress, string Hash)>> EpisodeProgressAsync(KrakarrDbContext db, ITorrentEngine engine, int seriesId, CancellationToken ct)
    {
        var active = engine.GetStatuses().Where(s => s.SeriesId == seriesId && !s.Imported)
            .DistinctBy(s => s.InfoHash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(s => s.InfoHash, s => s.Progress, StringComparer.OrdinalIgnoreCase);
        if (active.Count == 0) return [];
        var rows = await db.Downloads.AsNoTracking().Where(d => d.SeriesId == seriesId && !d.Imported).Select(d => new { d.InfoHash, d.EpisodeIds }).ToListAsync(ct);
        var result = new Dictionary<int, (double Progress, string Hash)>();
        foreach (var row in rows)
        {
            if (!active.TryGetValue(row.InfoHash, out var p)) continue;
            foreach (var e in row.EpisodeIds)
            {
                if (!result.TryGetValue(e, out var current) || p > current.Progress) result[e] = (p, row.InfoHash);
            }
        }

        return result;
    }

    /// <summary>The episode columns <see cref="ToDto(Core.Domain.Series, IEnumerable{EpisodeStat}, DateOnly, IReadOnlyDictionary{int, int})"/> needs.</summary>
    internal readonly record struct EpisodeStat(int SeasonNumber, DateOnly? AirDate, bool Monitored, int? EpisodeFileId, long FileSize)
    {
        public bool HasAired(DateOnly today) => AirDate is { } d && d <= today;
    }

    internal static SeriesDto ToDto(Core.Domain.Series s, DateOnly today, IReadOnlyDictionary<int, int> downloading) =>
        ToDto(s, s.Episodes.Select(e => new EpisodeStat(e.SeasonNumber, e.AirDate, e.Monitored, e.EpisodeFileId, e.EpisodeFile?.Size ?? 0)), today, downloading);

    internal static SeriesDto ToDto(Core.Domain.Series s, IEnumerable<EpisodeStat> episodes, DateOnly today, IReadOnlyDictionary<int, int> downloading)
    {
        static bool Counts(EpisodeStat e, DateOnly today) => e.EpisodeFileId is not null || (e.Monitored && e.HasAired(today));
        static long Size(IEnumerable<EpisodeStat> eps) => eps.Where(e => e.EpisodeFileId is not null).DistinctBy(e => e.EpisodeFileId).Sum(e => e.FileSize);
        var all = episodes as IReadOnlyCollection<EpisodeStat> ?? episodes.ToList();
        var regular = all.Where(e => e.SeasonNumber > 0).ToList();
        return new SeriesDto
        {
            Id = s.Id,
            TmdbId = s.TmdbId,
            TvdbId = s.TvdbId,
            ImdbId = s.ImdbId,
            Title = s.Title,
            MetadataTitle = s.MetadataTitle.Length > 0 ? s.MetadataTitle : s.Title,
            Year = s.Year,
            // The metadata source may have no overview (or none in the metadata language): fall back to the ratings provider's plot.
            Overview = string.IsNullOrWhiteSpace(s.Overview) ? s.OmdbPlot : s.Overview,
            PosterUrl = s.PosterUrl,
            FanartUrl = s.FanartUrl,
            Network = s.Network,
            Runtime = s.Runtime,
            Status = s.Status,
            Monitored = s.Monitored,
            SeasonFolder = s.SeasonFolder,
            QualityProfileId = s.QualityProfileId,
            Languages = s.Languages,
            Path = s.Path,
            LibraryId = s.LibraryId,
            Numbering = s.Numbering,
            AbsoluteNumbering = s.UsesAbsoluteNumbering,
            ContinuousNumbering = s.ContinuousNumbering,
            Added = s.Added,
            EpisodeCount = regular.Count(e => Counts(e, today)),
            EpisodeFileCount = regular.Count(e => e.EpisodeFileId is not null),
            SizeOnDisk = Size(all),
            NextAiring = regular.Where(e => e.AirDate > today).Select(e => e.AirDate).Min(),
            DownloadingCount = downloading.GetValueOrDefault(s.Id),
            Seasons = s.Seasons.OrderBy(x => x.SeasonNumber).Select(season =>
            {
                var eps = all.Where(e => e.SeasonNumber == season.SeasonNumber).ToList();
                return new SeasonDto(season.SeasonNumber, season.Monitored, eps.Count(e => Counts(e, today)), eps.Count(e => e.EpisodeFileId is not null), eps.Count, Size(eps));
            }).ToList(),
            Omdb = RatingsInfo.From(s),
        };
    }
}
