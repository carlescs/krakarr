using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Jobs;
using Krakarr.Core.Metadata;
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
    public DateTimeOffset Added { get; init; }
    /// <summary>Aired, monitored episodes plus any episode that has a file (Sonarr's definition).</summary>
    public int EpisodeCount { get; init; }
    public int EpisodeFileCount { get; init; }
    public long SizeOnDisk { get; init; }
    public DateOnly? NextAiring { get; init; }
    public int DownloadingCount { get; init; }
    public IReadOnlyList<SeasonDto> Seasons { get; init; } = [];
    /// <summary>Scores and facts from OMDb, as last stored; null when OMDb hasn't been asked yet.</summary>
    public OmdbInfo? Omdb { get; init; }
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
public sealed record UpdateSeriesRequest(bool Monitored, int QualityProfileId, bool SeasonFolder, IReadOnlyList<string>? Languages = null, string? Title = null,
    int? LibraryId = null, EpisodeNumbering? Numbering = null);
public sealed record MonitorRequest(bool Monitored);
/// <param name="Unmonitor">Also unmonitor the episodes of the deleted files, so searches don't fetch them again.</param>
public sealed record DeleteEpisodeFilesRequest(IReadOnlyList<int> Ids, bool Unmonitor = false);
/// <summary>A video file in the series folder that is not in the library (see <see cref="UntrackedEpisodeFile"/>).</summary>
/// <param name="Episodes">Episode codes its name maps to ("S01E08"), or null when it maps to none (<paramref name="Problem"/> says why).</param>
public sealed record UntrackedFileDto(string RelativePath, long Size, DateTimeOffset Modified, string Quality, string? Episodes, IReadOnlyList<int> EpisodeIds, string? Problem);
public sealed record SeriesSearchRequest(int? SeasonNumber, IReadOnlyList<int>? EpisodeIds);
public sealed record EpisodeReleaseDto(ReleaseInfo Release, string Quality, int QualityWeight, bool Approved, IReadOnlyList<string> Rejections, string? Episodes, bool SeasonPack, IReadOnlyList<string> Languages,
    IReadOnlyList<string> CustomFormats, int CustomFormatScore)
{
    public static EpisodeReleaseDto From(EpisodeDecision d) => new(d.Release, d.Quality.Name, d.Quality.Weight, d.Approved, d.Rejections,
        d.Episodes.Count > 0 ? SeriesService.Codes(d.Episodes) : null, d.IsSeasonPack, d.Languages,
        d.CustomFormats.Select(f => f.Name).ToList(), d.CustomFormatScore);
}
public sealed record GrabEpisodeReleaseRequest(ReleaseInfo Release);

public static class SeriesEndpoints
{
    public const int DefaultPageSize = 60;
    /// <summary>Most files one <c>DELETE series/{id}/untrackedfiles</c> may name (they travel in the query string).</summary>
    public const int MaxUntrackedPathsPerRequest = 50;
    public const int MaxPageSize = 200;

    public static IEndpointRouteBuilder MapSeriesEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/series").WithTags("Series");

        group.MapGet("/", async (int? page, int? pageSize, string? q, string? filter, string? sort, bool? desc, double? minRating, int? library,
            HttpContext http, KrakarrDbContext db, ITorrentEngine engine, TimeProvider time, CancellationToken ct) =>
        {
            var currentPage = Math.Max(1, page ?? 1);
            var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
            var today = Today(time);
            var userId = MediaSubscriptions.GetUserId(http.User);

            var (filtered, isFiltered) = FilterSeries(db, q, filter, userId, today, minRating, library);
            var total = await filtered.CountAsync(ct);
            var libraryTotal = isFiltered ? await db.Series.CountAsync(s => library == null || s.LibraryId == library, ct) : total;

            var skip = (currentPage - 1) * size;
            IReadOnlyList<SeriesListItemDto> items;
            if (skip >= total)
            {
                items = [];
            }
            else
            {
                var downloading = DownloadingBySeries(engine);
                var sortKey = sort?.ToLowerInvariant();
                if (sortKey is "episodes" or "nextairing")
                {
                    var rows = await SortSeriesByEpisodeStats(filtered, sortKey, desc == true, today)
                        .Skip(skip).Take(size)
                        .ToListAsync(ct);
                    items = rows.Select(s => new SeriesListItemDto(
                        s.Id, s.Title, s.Year, s.PosterUrl, s.Status, s.Monitored,
                        s.EpisodeCount, s.EpisodeFileCount, s.NextAiring, downloading.GetValueOrDefault(s.Id), s.Network, s.ImdbRating, s.RottenTomatoes)).ToList();
                }
                else
                {
                    var list = await SortSeries(filtered, sortKey, desc == true)
                        .Skip(skip).Take(size)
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

            return new SeriesListPageDto(items, currentPage, size, total, libraryTotal);
        });

        // Matching series ids in display order, for "Select all" and Shift+click range selection across pages.
        group.MapGet("/ids", async (string? q, string? filter, string? sort, bool? desc, double? minRating, int? library,
            HttpContext http, KrakarrDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            var today = Today(time);
            var userId = MediaSubscriptions.GetUserId(http.User);
            var (filtered, _) = FilterSeries(db, q, filter, userId, today, minRating, library);
            var sortKey = sort?.ToLowerInvariant();
            if (sortKey is "episodes" or "nextairing")
            {
                return await SortSeriesByEpisodeStats(filtered, sortKey, desc == true, today)
                    .Select(s => s.Id)
                    .Take(BulkLimits.MaxIds)
                    .ToListAsync(ct);
            }

            return await SortSeries(filtered, sortKey, desc == true)
                .Select(s => s.Id)
                .Take(BulkLimits.MaxIds)
                .ToListAsync(ct);
        });

        // Library import: scan a root folder for existing show folders, then import selected ones in place.
        group.MapGet("/import/scan", async (int rootFolderId, KrakarrDbContext db, LibraryImport.SeriesLibraryImport import, CancellationToken ct) =>
        {
            var root = await db.RootFolders.AsNoTracking().FirstOrDefaultAsync(r => r.Id == rootFolderId && r.MediaType == MediaType.Series, ct);
            if (root is null) return Results.NotFound();
            if (!Directory.Exists(root.Path)) return Results.Problem($"Root folder {root.Path} is not accessible", statusCode: 400);
            return Results.Ok(await import.ScanAsync(root, ct));
        });

        group.MapPost("/import", async (List<LibraryImport.SeriesImportItem> items, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct) =>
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
                var lines = new List<string>();
                foreach (var item in items)
                {
                    try
                    {
                        lines.Add(await import.ImportAsync(item, token));
                        if (item.SearchForMissing && item.Monitor != MonitorMode.None)
                        {
                            var seriesId = await sp.GetRequiredService<KrakarrDbContext>().Series.Where(s => s.Path == System.IO.Path.TrimEndingDirectorySeparator(item.Path)).Select(s => s.Id).FirstAsync(token);
                            lines.Add(await sp.GetRequiredService<SeriesService>().AutoSearchAsync(seriesId, null, null, token));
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
        });

        group.MapGet("/lookup", async (string term, ISeriesMetadata metadata, KrakarrDbContext db, CancellationToken ct) =>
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
        });

        group.MapPost("/", async (AddSeriesRequest req, HttpContext http, SeriesService service, KrakarrDbContext db, ICommandQueue commands,
            TimeProvider time, CancellationToken ct) =>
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
        });

        group.MapGet("/{id:int}", async (int id, SeriesService service, ITorrentEngine engine, TimeProvider time, CancellationToken ct) =>
            await service.LoadAsync(id, ct) is { } s ? Results.Ok(ToDto(s, Today(time), DownloadingBySeries(engine))) : Results.NotFound());

        group.MapPut("/{id:int}", async (int id, UpdateSeriesRequest req, KrakarrDbContext db, CancellationToken ct) =>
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

            if (req.Numbering is { } numbering)
            {
                if (!Enum.IsDefined(numbering)) return Results.Problem("Unknown episode numbering", statusCode: 400);
                series.Numbering = numbering;
            }

            if (req.Title is { } title)
            {
                if (title.Trim().Length > SeriesService.MaxTitleLength) return Results.Problem($"Title must be at most {SeriesService.MaxTitleLength} characters", statusCode: 400);
                SeriesService.SetTitle(series, title);
            }

            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        // Alternate titles: metadata and scene titles are read-only, the user's own can be replaced.
        group.MapGet("/{id:int}/titles", async (int id, KrakarrDbContext db, CancellationToken ct) =>
        {
            if (!await db.Series.AnyAsync(s => s.Id == id, ct)) return Results.NotFound();
            var titles = await db.AlternateTitles.AsNoTracking().Where(t => t.SeriesId == id).ToListAsync(ct);
            return Results.Ok(Media.Parsing.AlternateTitles.ToDtos(titles));
        });

        group.MapPut("/{id:int}/titles", async (int id, UpdateAlternateTitlesRequest req, KrakarrDbContext db, CancellationToken ct) =>
        {
            var series = await db.Series.Include(s => s.AlternateTitles).FirstOrDefaultAsync(s => s.Id == id, ct);
            if (series is null) return Results.NotFound();
            var (removed, error) = Media.Parsing.AlternateTitles.SetUserTitles(
                series.AlternateTitles, req.Titles, [series.Title, series.MetadataTitle], SeriesService.NormalizeTitle);
            if (error is not null) return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            db.AlternateTitles.RemoveRange(removed);
            await db.SaveChangesAsync(ct);
            return Results.Ok(Media.Parsing.AlternateTitles.ToDtos(series.AlternateTitles));
        });

        group.MapDelete("/{id:int}", async (int id, bool? deleteFiles, KrakarrDbContext db, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct) =>
        {
            var series = await db.Series.FirstOrDefaultAsync(s => s.Id == id, ct);
            if (series is null) return Results.NotFound();
            return await DeleteAsync(db, engine, mediaServers, series, deleteFiles == true, ct) is { } error
                ? Results.Problem(error, statusCode: StatusCodes.Status400BadRequest)
                : Results.NoContent();
        });

        // Bulk actions on a multi-selection of the series table.
        group.MapPut("/bulk", async (BulkEditRequest req, KrakarrDbContext db, CancellationToken ct) =>
        {
            if (BulkLimits.Clean(req.Ids) is not { } ids) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
            if (req.Monitored is null && req.QualityProfileId is null && req.LibraryId is null) return Results.Problem("Nothing to change", statusCode: 400);
            if (req.LibraryId is { } targetLibrary && !await db.LibraryHoldsAsync(targetLibrary, MediaType.Series, ct))
                return Results.Problem("Library does not exist", statusCode: 400);
            if (req.QualityProfileId is { } profileId && !await db.QualityProfiles.AnyAsync(p => p.Id == profileId, ct))
                return Results.Problem("Quality profile does not exist", statusCode: 400);
            var affected = await db.Series.Where(x => ids.Contains(x.Id)).ExecuteUpdateAsync(s =>
            {
                if (req.Monitored is { } monitored) s.SetProperty(x => x.Monitored, monitored);
                if (req.QualityProfileId is { } qualityProfileId) s.SetProperty(x => x.QualityProfileId, qualityProfileId);
                if (req.LibraryId is { } libraryId) s.SetProperty(x => x.LibraryId, libraryId);
            }, ct);
            return Results.Ok(new BulkResult(affected, []));
        });

        // Admins (RoleAccess): stop monitoring every finished series at once, from the series list menu.
        group.MapPost("/finished/unmonitor", async (KrakarrDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            var affected = await db.Series.Where(s => s.Monitored).Where(FinishedSeries.Predicate(Today(time)))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Monitored, false), ct);
            return Results.Ok(new BulkResult(affected, []));
        });

        group.MapPost("/bulk/search", async (BulkIdsRequest req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct) =>
        {
            if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
            var ids = await db.Series.AsNoTracking().Where(x => requested.Contains(x.Id)).OrderBy(x => x.SortTitle).Select(x => x.Id).ToListAsync(ct);
            if (ids.Count == 0) return Results.NotFound();
            var command = commands.Enqueue($"Search missing: {ids.Count} series", async (sp, token) =>
            {
                var scopedDb = sp.GetRequiredService<KrakarrDbContext>();
                var service = sp.GetRequiredService<SeriesService>();
                var (searched, failures) = (0, new List<string>());
                foreach (var id in ids)
                {
                    scopedDb.ChangeTracker.Clear(); // don't keep every searched series (and its episodes) tracked
                    try
                    {
                        await service.AutoSearchAsync(id, null, null, token);
                        searched++;
                    }
                    catch (KeyNotFoundException)
                    {
                        // Deleted since the command was queued.
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failures.Add(ex.Message);
                    }
                }

                return BulkLimits.Summary($"Searched {searched} series", failures);
            });
            return Results.Accepted(value: command);
        });

        group.MapPost("/bulk/refresh", async (BulkIdsRequest req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct) =>
        {
            if (BulkLimits.Clean(req.Ids) is not { } requested) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
            var ids = await db.Series.AsNoTracking().Where(x => requested.Contains(x.Id)).OrderBy(x => x.SortTitle).Select(x => x.Id).ToListAsync(ct);
            if (ids.Count == 0) return Results.NotFound();
            var command = commands.Enqueue($"Refresh: {ids.Count} series", async (sp, token) =>
            {
                var scopedDb = sp.GetRequiredService<KrakarrDbContext>();
                var service = sp.GetRequiredService<SeriesService>();
                var (refreshed, failures, skipMetadata) = (0, new List<string>(), false);
                foreach (var id in ids)
                {
                    scopedDb.ChangeTracker.Clear(); // RefreshAsync saves; don't keep every refreshed series (and its episodes) tracked
                    var series = await service.LoadAsync(id, token);
                    if (series is null) continue;
                    if (skipMetadata)
                    {
                        await service.RescanDiskAsync(series, token);
                        continue;
                    }

                    try
                    {
                        await service.RefreshAsync(series, token);
                        refreshed++;
                    }
                    catch (MetadataException ex)
                    {
                        failures.Add($"{series.Title}: {ex.Message}");
                        if (failures.Count >= 3 && refreshed == 0) skipMetadata = true; // likely a missing key or the source is down; still rescan disk
                    }
                }

                return BulkLimits.Summary($"Refreshed {refreshed} series", failures);
            });
            return Results.Accepted(value: command);
        });

        group.MapPost("/bulk/delete", async (BulkDeleteRequest req, KrakarrDbContext db, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct) =>
        {
            if (BulkLimits.Clean(req.Ids) is not { } ids) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
            var (deleted, errors) = (0, new List<string>());
            foreach (var id in ids)
            {
                db.ChangeTracker.Clear(); // one series tracked at a time
                var series = await db.Series.FirstOrDefaultAsync(x => x.Id == id, ct);
                if (series is null) continue;
                try
                {
                    if (await DeleteAsync(db, engine, mediaServers, series, req.DeleteFiles, ct) is { } error) errors.Add(error);
                    else deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{series.Title}: {ex.Message}");
                }
            }

            return Results.Ok(new BulkResult(deleted, errors));
        });

        group.MapGet("/{id:int}/episodes", async (int id, KrakarrDbContext db, ITorrentEngine engine, TimeProvider time, CancellationToken ct) =>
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
        });

        // Media info of one episode file, for the episode dialog (kept out of the episode list, which can be long).
        group.MapGet("/{id:int}/episodefiles/{fileId:int}/mediainfo", async (int id, int fileId, KrakarrDbContext db, ISettingsService settings, CancellationToken ct) =>
        {
            var file = await db.EpisodeFiles.AsNoTracking().Where(f => f.Id == fileId && f.SeriesId == id)
                .Select(f => new { f.MediaInfo, f.SceneName }).FirstOrDefaultAsync(ct);
            if (file is null) return Results.NotFound();
            var series = await db.Series.AsNoTracking().Where(s => s.Id == id).Select(s => new { s.Runtime, s.Languages }).FirstAsync(ct);
            var runtimes = await db.Episodes.AsNoTracking().Where(e => e.EpisodeFileId == fileId).Select(e => e.Runtime).ToListAsync(ct);
            var wanted = (await settings.GetAsync<LanguageSettings>(ct)).For(series.Languages);
            return Results.Ok(MediaInfoDto.From(file.MediaInfo, runtimes.Sum(r => r > 0 ? r : series.Runtime), file.SceneName, wanted));
        });

        // Video files in the series folder that no episode points at (upgrade leftovers, second copies), so they can be removed.
        group.MapGet("/{id:int}/untrackedfiles", async (int id, KrakarrDbContext db, CancellationToken ct) =>
        {
            var series = await db.Series.AsNoTracking().Include(s => s.Episodes).FirstOrDefaultAsync(s => s.Id == id, ct);
            if (series is null) return Results.NotFound();
            var files = await UntrackedEpisodeFiles.ListAsync(db, series, ct);
            return Results.Ok(files.Select(f => new UntrackedFileDto(f.RelativePath, f.Size, f.Modified, f.Quality.Name,
                f.Episodes is { Count: > 0 } e ? SeriesService.Codes(e) : null, f.Episodes?.Select(x => x.Id).ToList() ?? [], f.Problem)).ToList());
        });

        // Paths go in the query (?path=a&path=b, relative to the series folder, as the listing gives them): bodies on DELETE get
        // dropped by some proxies. The cap keeps the URL short; the UI sends larger selections in batches.
        group.MapDelete("/{id:int}/untrackedfiles", async (int id, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "path")] string[]? paths, KrakarrDbContext db,
            Krakarr.Core.Events.IEventHub eventHub, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct) =>
        {
            if (paths is not { Length: > 0 and <= MaxUntrackedPathsPerRequest })
                return Results.Problem($"Name between 1 and {MaxUntrackedPathsPerRequest} files.", statusCode: 400);
            var series = await db.Series.AsNoTracking().Include(s => s.Episodes).FirstOrDefaultAsync(s => s.Id == id, ct);
            if (series is null) return Results.NotFound();
            // Only files the listing would show: never one the library tracks, nor anything outside the folder or not a video.
            var untracked = (await UntrackedEpisodeFiles.ListAsync(db, series, ct)).ToDictionary(f => f.RelativePath, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var errors = new List<string>();
            var history = new List<HistoryEntry>();
            foreach (var relative in paths.Distinct())
            {
                if (!untracked.TryGetValue(relative, out var file))
                {
                    errors.Add($"{relative}: not an untracked video file of this series");
                    continue;
                }

                try
                {
                    LibraryFiles.DeleteVideo(series.Path, file.RelativePath);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{relative}: {ex.Message}");
                    continue;
                }

                mediaServers.PathChanged(Path.GetDirectoryName(file.Path) ?? series.Path);
                var entry = new HistoryEntry
                {
                    EventType = HistoryEventType.FileDeleted,
                    SourceTitle = file.RelativePath,
                    SeriesId = series.Id,
                    QualityId = file.Quality.Id,
                    Message = "Deleted manually (file not in the library)",
                };
                db.History.Add(entry);
                history.Add(entry);
            }

            await db.SaveChangesAsync(ct);
            foreach (var entry in history) await eventHub.PublishAsync(Krakarr.Core.Events.EventNames.HistoryAdded, entry, ct);
            if (history.Count > 0) await eventHub.PublishAsync(Krakarr.Core.Events.EventNames.SeriesUpdated, new { series.Id }, ct);
            return Results.Ok(new BulkResult(history.Count, errors));
        });

        group.MapPut("/{id:int}/seasons/{season:int}", async (int id, int season, MonitorRequest req, KrakarrDbContext db, CancellationToken ct) =>
        {
            var row = await db.Seasons.FirstOrDefaultAsync(s => s.SeriesId == id && s.SeasonNumber == season, ct);
            if (row is null) return Results.NotFound();
            row.Monitored = req.Monitored;
            await db.Episodes.Where(e => e.SeriesId == id && e.SeasonNumber == season)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Monitored, req.Monitored), ct);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapPost("/{id:int}/refresh", async (int id, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct) =>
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
        });

        // Organize: rename/move existing files (and optionally the series folder) to match the naming settings.
        group.MapGet("/{id:int}/organize", async (int id, SeriesOrganizer organizer, CancellationToken ct) =>
            await organizer.PreviewAsync(id, ct) is { } preview ? Results.Ok(preview) : Results.NotFound());

        group.MapPost("/{id:int}/organize", async (int id, OrganizeRequest? req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct) =>
        {
            var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (series is null) return Results.NotFound();
            var renameFolder = req?.RenameFolder ?? false;
            var command = commands.Enqueue($"Organize: {series.Title}", async (sp, token) =>
                await sp.GetRequiredService<SeriesOrganizer>().OrganizeAsync(id, renameFolder, token));
            return Results.Accepted(value: command);
        });

        group.MapPost("/{id:int}/search", async (int id, SeriesSearchRequest? req, KrakarrDbContext db, ICommandQueue commands, CancellationToken ct) =>
        {
            var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (series is null) return Results.NotFound();
            var label = req?.EpisodeIds is { Count: > 0 } ? "episode" : req?.SeasonNumber is { } n ? $"season {n}" : "missing";
            var command = commands.Enqueue($"Search {label}: {series.Title}", async (sp, token) =>
                await sp.GetRequiredService<SeriesService>().AutoSearchAsync(id, req?.SeasonNumber, req?.EpisodeIds, token));
            return Results.Accepted(value: command);
        });

        // With "Accept: application/x-ndjson" the releases stream in as each indexer answers (SearchStream).
        group.MapGet("/{id:int}/releases", async (int id, int? season, int? episodeId, HttpRequest request, SeriesService service, CancellationToken ct) =>
        {
            var series = await service.LoadAsync(id, ct);
            if (series is null) return Results.NotFound();
            var episode = episodeId is { } eid ? series.Episodes.FirstOrDefault(e => e.Id == eid) : null;
            if (episodeId is not null && episode is null) return Results.NotFound();
            if (episode is null && season is null) return Results.Problem("Specify a season or an episode", statusCode: 400);

            if (SearchStream.Requested(request)) return SearchStream.Result(service.SearchStreamAsync(series, season, episode, ct));

            var (decisions, errors, indexers) = await service.SearchAsync(series, season, episode, requireMonitored: false, ct);
            return Results.Ok(new
            {
                Releases = decisions.Select(EpisodeReleaseDto.From),
                Errors = errors,
                Indexers = indexers,
            });
        });

        group.MapPost("/{id:int}/releases/grab", async (int id, GrabEpisodeReleaseRequest req, SeriesService service, TimeProvider time, CancellationToken ct) =>
        {
            var series = await service.LoadAsync(id, ct);
            if (series is null) return Results.NotFound();
            var decision = EpisodeDecisionEngine.Evaluate(series, series.QualityProfile!, series.Episodes, req.Release, null, false, Today(time));
            if (decision.Episodes.Count == 0)
            {
                return Results.Problem($"Cannot map release to episodes: {string.Join("; ", decision.Rejections)}", statusCode: 400);
            }

            try
            {
                return Results.Ok(await service.GrabAsync(series, req.Release, decision.Episodes, ct));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPut("/api/v1/episodes/{id:int}", async (int id, MonitorRequest req, KrakarrDbContext db, CancellationToken ct) =>
        {
            var updated = await db.Episodes.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Monitored, req.Monitored), ct);
            return updated > 0 ? Results.NoContent() : Results.NotFound();
        }).WithTags("Series");

        app.MapDelete("/api/v1/episodefiles/{id:int}", async (int id, bool? unmonitor, KrakarrDbContext db, Krakarr.Core.Events.IEventHub eventHub, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct) =>
        {
            var result = await EpisodeFileDeletion.DeleteAsync(db, eventHub, mediaServers, [id], unmonitor == true, ct);
            if (result.Errors.Count > 0) return Results.Problem(result.Errors[0], statusCode: StatusCodes.Status400BadRequest);
            return result.Affected > 0 ? Results.NoContent() : Results.NotFound();
        }).WithTags("Series");

        app.MapPost("/api/v1/episodefiles/bulk/delete", async (DeleteEpisodeFilesRequest req, KrakarrDbContext db, Krakarr.Core.Events.IEventHub eventHub, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, CancellationToken ct) =>
        {
            if (BulkLimits.Clean(req.Ids) is not { } ids) return Results.Problem(BulkLimits.InvalidMessage, statusCode: 400);
            return Results.Ok(await EpisodeFileDeletion.DeleteAsync(db, eventHub, mediaServers, ids.ToList(), req.Unmonitor, ct));
        }).WithTags("Series");

        app.MapSeriesDiscoveryEndpoints();
        return app;
    }

    /// <summary>Removes a tracked series, and its folder when asked. Returns why not, or null when deleted.</summary>
    private static async Task<string?> DeleteAsync(KrakarrDbContext db, ITorrentEngine engine, Krakarr.Core.MediaServers.IMediaServerNotifier mediaServers, Krakarr.Core.Domain.Series series, bool deleteFiles, CancellationToken ct)
    {
        // Downloads still in progress (or finished but not imported) are useless once the title is gone: remove them
        // and their data first, so a failure leaves the title in place to retry.
        var id = series.Id;
        if (await LibraryDownloadCleanup.RemovePendingAsync(db, engine, d => d.SeriesId == id, ct) is { } downloadError)
            return $"{series.Title}: {downloadError}";

        if (deleteFiles && Directory.Exists(series.Path))
        {
            // Only ever delete strictly inside a configured root folder (never a root itself or anything outside).
            var roots = await db.RootFolders.AsNoTracking().Select(r => r.Path).ToListAsync(ct);
            if (!Krakarr.Media.Files.LibraryPaths.CanDeleteRecursively(roots, series.Path))
            {
                return $"Refusing to delete {series.Path}: it is not inside a configured root folder";
            }

            Directory.Delete(series.Path, recursive: true);
            mediaServers.PathChanged(series.Path);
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
        KrakarrDbContext db, string? q, string? filter, int? userId, DateOnly today, double? minRating = null, int? library = null)
    {
        IQueryable<Core.Domain.Series> query = db.Series.AsNoTracking();
        // The library is the scope of the list, not a filter: LibraryTotal counts the library's titles.
        if (library is { } libraryId) query = query.Where(s => s.LibraryId == libraryId);
        var isFiltered = false;

        // Minimum IMDb rating (from OMDb): shows without a rating don't match.
        if (minRating is > 0)
        {
            var min = minRating.Value;
            query = query.Where(s => s.ImdbRating != null && s.ImdbRating >= min);
            isFiltered = true;
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim().ToLowerInvariant();
            // The network matches too, so "netflix" lists the Netflix shows.
            query = query.Where(s => s.Title.ToLower().Contains(term) || (s.Network != null && s.Network.ToLower().Contains(term)));
            isFiltered = true;
        }

        switch (filter?.ToLowerInvariant())
        {
            case "following":
                isFiltered = true;
                query = userId is { } uid
                    ? query.Where(s => db.MediaSubscriptions.Any(sub => sub.UserId == uid && sub.SeriesId == s.Id))
                    : query.Where(_ => false);
                break;
            case "missing":
                isFiltered = true;
                query = query.Where(s => s.Monitored && s.Episodes.Any(e => e.SeasonNumber > 0 && e.EpisodeFileId == null && e.Monitored && e.AirDate != null && e.AirDate <= today));
                break;
            case "continuing":
                isFiltered = true;
                query = query.Where(s => s.Status != SeriesStatus.Ended);
                break;
            case "ended":
                isFiltered = true;
                query = query.Where(s => s.Status == SeriesStatus.Ended);
                break;
            case "unmonitored":
                isFiltered = true;
                query = query.Where(s => !s.Monitored);
                break;
        }

        return (query, isFiltered);
    }

    private static IOrderedQueryable<Core.Domain.Series> SortSeries(IQueryable<Core.Domain.Series> query, string? sort, bool desc) =>
        sort switch
        {
            // Scores from OMDb; shows without one always go last.
            "imdb" => (desc
                    ? query.OrderBy(s => s.ImdbRating == null ? 1 : 0).ThenByDescending(s => s.ImdbRating).ThenByDescending(s => s.ImdbVotes)
                    : query.OrderBy(s => s.ImdbRating == null ? 1 : 0).ThenBy(s => s.ImdbRating).ThenBy(s => s.ImdbVotes))
                .ThenBy(s => s.SortTitle)
                .ThenBy(s => s.Id),
            "tomatoes" => (desc
                    ? query.OrderBy(s => s.RottenTomatoes == null ? 1 : 0).ThenByDescending(s => s.RottenTomatoes)
                    : query.OrderBy(s => s.RottenTomatoes == null ? 1 : 0).ThenBy(s => s.RottenTomatoes))
                .ThenBy(s => s.SortTitle)
                .ThenBy(s => s.Id),
            "year" => (desc
                    ? query.OrderBy(s => s.Year == 0 ? 1 : 0).ThenByDescending(s => s.Year)
                    : query.OrderBy(s => s.Year == 0 ? 1 : 0).ThenBy(s => s.Year))
                .ThenBy(s => s.SortTitle)
                .ThenBy(s => s.Id),
            // Shows without a network always go last.
            "network" => (desc
                    ? query.OrderBy(s => s.Network == null ? 1 : 0).ThenByDescending(s => s.Network)
                    : query.OrderBy(s => s.Network == null ? 1 : 0).ThenBy(s => s.Network))
                .ThenBy(s => s.SortTitle)
                .ThenBy(s => s.Id),
            "status" => (desc
                    ? query.OrderByDescending(s => s.Status == SeriesStatus.Ended ? 1 : 0)
                    : query.OrderBy(s => s.Status == SeriesStatus.Ended ? 1 : 0))
                .ThenBy(s => s.SortTitle)
                .ThenBy(s => s.Id),
            _ => desc
                ? query.OrderByDescending(s => s.SortTitle).ThenByDescending(s => s.Id)
                : query.OrderBy(s => s.SortTitle).ThenBy(s => s.Id),
        };

    private static IOrderedQueryable<SeriesWithEpisodeStats> SortSeriesByEpisodeStats(
        IQueryable<Core.Domain.Series> query, string sort, bool desc, DateOnly today)
    {
        var projected = query.Select(s => new SeriesWithEpisodeStats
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

        if (sort == "episodes")
        {
            var byCompletion = desc
                ? projected.OrderByDescending(x => x.EpisodeCount == 0 ? 0.0 : (double)x.EpisodeFileCount / x.EpisodeCount)
                : projected.OrderBy(x => x.EpisodeCount == 0 ? 0.0 : (double)x.EpisodeFileCount / x.EpisodeCount);
            return byCompletion.ThenBy(x => x.SortTitle).ThenBy(x => x.Id);
        }

        // nextAiring: shows with no upcoming episode always go last.
        var byKnown = projected.OrderBy(x => x.NextAiring == null ? 1 : 0);
        return (desc ? byKnown.ThenByDescending(x => x.NextAiring) : byKnown.ThenBy(x => x.NextAiring))
            .ThenBy(x => x.SortTitle)
            .ThenBy(x => x.Id);
    }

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
            // The metadata source may have no overview (or none in the metadata language): fall back to OMDb's English plot.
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
            Omdb = OmdbInfo.From(s),
        };
    }
}
