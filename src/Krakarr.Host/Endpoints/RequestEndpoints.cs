using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Core.Metadata;
using Krakarr.Core.Push;
using Krakarr.Core.Querying;
using Krakarr.Data;
using Krakarr.Host.Auth;
using Krakarr.Movies;
using Krakarr.Series;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Endpoints;

public sealed record CreateMediaRequest(
    MediaType MediaType,
    int TmdbId = 0,
    RequestKind Kind = RequestKind.Add,
    int? LibraryId = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    int? QualityProfileId = null);

/// <summary>
/// Options chosen when approving.
/// <see cref="RequestKind.Add"/>: movies use <see cref="Monitored"/>, <see cref="MinimumAvailability"/> and
/// <see cref="SearchNow"/>; series use <see cref="Monitor"/>, <see cref="SeasonFolder"/>, <see cref="SearchNow"/> and <see cref="Title"/> (null = the metadata title).
/// <see cref="RequestKind.Download"/>: uses <see cref="SearchNow"/>.
/// <see cref="RequestKind.Quality"/>: uses <see cref="QualityProfileId"/> (0 = keep the requested profile) and <see cref="SearchNow"/>.
/// </summary>
public sealed record ApproveMediaRequest(
    int QualityProfileId = 0,
    string RootFolderPath = "",
    bool Monitored = true,
    MinimumAvailability MinimumAvailability = MinimumAvailability.Released,
    MonitorMode Monitor = MonitorMode.All,
    bool SeasonFolder = true,
    bool SearchNow = true,
    string? Title = null);

public sealed record DeclineMediaRequest(string? Reason);

/// <summary>How much of a requested title is in the library: Missing (added, nothing downloaded yet), Partial or Available.</summary>
public enum RequestAvailability { Missing, Partial, Available }

public sealed record MediaRequestDto(
    int Id,
    RequestKind Kind,
    MediaType MediaType,
    int TmdbId,
    int? TvdbId,
    string Title,
    int Year,
    string? PosterUrl,
    RequestStatus Status,
    int RequestedById,
    string? RequestedBy,
    DateTimeOffset RequestedAt,
    string? ProcessedBy,
    DateTimeOffset? ProcessedAt,
    string? DeclineReason,
    /// <summary>Library movie or series id, when the title is in the library.</summary>
    int? LibraryId,
    /// <summary>Null when the title is not in the library or for quality-change requests.</summary>
    RequestAvailability? Availability,
    int? SeasonNumber,
    int? EpisodeNumber,
    string? EpisodeTitle,
    int? QualityProfileId,
    string? QualityProfileName);

public sealed record MediaRequestPage(IReadOnlyList<MediaRequestDto> Results, int Page, int TotalPages, int Total);

/// <summary>
/// Seerr-style requests. Every signed-in user may request new titles, ask to download an undownloaded library
/// movie/season/episode, or request another quality profile for a library title, and see or withdraw their own
/// pending requests; admins and managers see everyone's and approve or decline them.
/// <see cref="RoleAccess"/> keeps approve/decline to staff; ownership is checked here.
/// </summary>
public static class RequestEndpoints
{
    public const int PageSize = 50;

    /// <summary>Caps how many open requests one user can pile up.</summary>
    public const int MaxPendingPerUser = 100;

    /// <summary>List sort keys: newest requests first by default; unknown years (0) go last.</summary>
    internal static readonly SortMap<MediaRequest> Sort = new SortMap<MediaRequest>(r => r.Id, "requested")
        .Add("requested", r => r.RequestedAt, defaultDesc: true)
        .Add("title", r => r.Title.ToLower())
        .Add("year", r => r.Year == 0 ? (int?)null : r.Year, defaultDesc: true);

    public static IEndpointRouteBuilder MapRequestEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/requests").WithTags("Requests");

        group.MapGet("/", async (string? status, int? page, string? sort, bool? desc, HttpContext http, KrakarrDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            var query = Visible(db.MediaRequests.AsNoTracking(), http);
            if (!string.IsNullOrEmpty(status))
            {
                if (!Enum.TryParse<RequestStatus>(status, ignoreCase: true, out var s) || !Enum.IsDefined(s))
                    return Results.Problem($"Unknown status '{status}'", statusCode: StatusCodes.Status400BadRequest);
                query = query.Where(r => r.Status == s);
            }

            if (!Sort.TryApply(query, sort, desc, out var ordered))
                return Results.Problem(Sort.UnknownKeyMessage(sort), statusCode: StatusCodes.Status400BadRequest);

            var total = await query.CountAsync(ct);
            var totalPages = Math.Max(1, (total + PageSize - 1) / PageSize);
            var current = Math.Clamp(page ?? 1, 1, totalPages);
            var rows = await Project(ordered
                .Skip((current - 1) * PageSize).Take(PageSize)).ToListAsync(ct);
            return Results.Ok(new MediaRequestPage(await WithAvailabilityAsync(db, rows, Today(time), ct), current, totalPages, total));
        });

        // The open add request for a title, if any (whoever made it), so TMDB preview pages can show "Requested".
        group.MapGet("/tmdb/{mediaType}/{tmdbId:int}", async (MediaType mediaType, int tmdbId, KrakarrDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            var rows = await Project(db.MediaRequests.AsNoTracking()
                .Where(r => r.Kind == RequestKind.Add && r.MediaType == mediaType && r.TmdbId == tmdbId && r.Status == RequestStatus.Pending)
                .OrderByDescending(r => r.RequestedAt).Take(1)).ToListAsync(ct);
            return rows.Count == 0 ? Results.NoContent() : Results.Ok((await WithAvailabilityAsync(db, rows, Today(time), ct))[0]);
        });

        // Open download and quality requests for a library movie or series (whoever made them), so detail pages can show "Requested".
        group.MapGet("/library/{mediaType}/{libraryId:int}", async (MediaType mediaType, int libraryId, KrakarrDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            if (!Enum.IsDefined(mediaType) || libraryId <= 0)
                return Results.Problem("A valid media type and library id are required.", statusCode: StatusCodes.Status400BadRequest);
            var query = db.MediaRequests.AsNoTracking()
                .Where(r => r.Kind != RequestKind.Add && r.MediaType == mediaType && r.Status == RequestStatus.Pending
                    && (mediaType == MediaType.Movie ? r.MovieId == libraryId : r.SeriesId == libraryId))
                .OrderByDescending(r => r.RequestedAt);
            var rows = await Project(query).ToListAsync(ct);
            return Results.Ok(await WithAvailabilityAsync(db, rows, Today(time), ct));
        });

        group.MapPost("/", async (CreateMediaRequest req, HttpContext http, KrakarrDbContext db, ITmdbClient tmdb, ISeriesDiscovery seriesDiscovery,
            IEventHub events, IPushNotifier push, TimeProvider time, CancellationToken ct) =>
        {
            if (http.User.GetUserId() is not { } userId)
                return Results.Problem("Requests are made by user accounts, not the API key.", statusCode: StatusCodes.Status400BadRequest);
            if (!Enum.IsDefined(req.MediaType) || !Enum.IsDefined(req.Kind))
                return Results.Problem("A valid media type and request kind are required.", statusCode: StatusCodes.Status400BadRequest);
            if (await db.MediaRequests.CountAsync(r => r.RequestedById == userId && r.Status == RequestStatus.Pending, ct) >= MaxPendingPerUser)
                return Results.Problem($"You already have {MaxPendingPerUser} open requests. Wait for some to be handled first.", statusCode: StatusCodes.Status409Conflict);

            var (request, error) = req.Kind switch
            {
                RequestKind.Add => await BuildAddRequestAsync(req, userId, db, tmdb, seriesDiscovery, time, ct),
                RequestKind.Download => await BuildDownloadRequestAsync(req, userId, db, time, ct),
                RequestKind.Quality => await BuildQualityRequestAsync(req, userId, db, time, ct),
                _ => (null, Results.Problem("Unsupported request kind.", statusCode: StatusCodes.Status400BadRequest)),
            };
            if (error is not null || request is null) return error!;

            request.Title = Truncate(request.Title, 500)!;
            request.PosterUrl = Truncate(request.PosterUrl, 500);
            request.EpisodeTitle = Truncate(request.EpisodeTitle, 500);
            request.QualityProfileName = Truncate(request.QualityProfileName, 200);
            db.MediaRequests.Add(request);
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.RequestsUpdated, null, ct);
            push.Send(RequestPush.Created(http.User.Identity?.Name ?? "Someone", request.Title, request.Year, request.MediaType,
                request.Kind, request.SeasonNumber, request.EpisodeNumber, request.QualityProfileName));
            var dto = await DtoAsync(db, request.Id, Today(time), ct);
            return Results.Created($"/api/v1/requests/{request.Id}", dto);
        });

        // The caller has seen how their requests were handled (the Requests page calls this), so the bell stops
        // reporting approvals and declines.
        group.MapPost("/seen", async (HttpContext http, KrakarrDbContext db, IEventHub events, CancellationToken ct) =>
        {
            if (http.User.GetUserId() is not { } userId) return Results.NoContent();
            var changed = await db.MediaRequests.Where(r => r.RequestedById == userId && r.ResultUnseen)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResultUnseen, false), ct);
            if (changed > 0) await events.PublishAsync(EventNames.NotificationsUpdated, null, ct);
            return Results.NoContent();
        });

        // Users withdraw their own pending requests; staff remove any request.
        group.MapDelete("/{id:int}", async (int id, HttpContext http, KrakarrDbContext db, IEventHub events, CancellationToken ct) =>
        {
            var request = await db.MediaRequests.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (request is null) return Results.NotFound();
            if (!IsStaff(http))
            {
                if (request.RequestedById != http.User.GetUserId()) return Results.NotFound();
                if (request.Status != RequestStatus.Pending)
                    return Results.Problem("Only pending requests can be withdrawn.", statusCode: StatusCodes.Status409Conflict);
            }

            db.MediaRequests.Remove(request);
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.RequestsUpdated, null, ct);
            return Results.NoContent();
        });

        // Staff only (RoleAccess): adds the title, monitors and searches the requested movie/season/episode, or updates the quality profile.
        group.MapPost("/{id:int}/approve", async (int id, ApproveMediaRequest? body, HttpContext http, KrakarrDbContext db, MovieService movies,
            SeriesService series, ICommandQueue commands, IEventHub events, IPushNotifier push, TimeProvider time, CancellationToken ct) =>
        {
            var req = body ?? new ApproveMediaRequest();
            var request = await db.MediaRequests.Include(r => r.QualityProfile).FirstOrDefaultAsync(r => r.Id == id, ct);
            if (request is null) return Results.NotFound();
            if (request.Status == RequestStatus.Approved)
                return Results.Problem("This request has already been approved.", statusCode: StatusCodes.Status409Conflict);

            var processorId = http.User.GetUserId();
            var now = time.GetUtcNow();
            int? libraryId;
            var toldByAdd = false;

            switch (request.Kind)
            {
                case RequestKind.Add:
                {
                    // Adding the title approves its pending requests and tells their requesters (MediaRequestUpdates).
                    if (!await InLibraryAsync(db, request.MediaType, request.TmdbId, request.TvdbId, ct))
                    {
                        toldByAdd = request.Status == RequestStatus.Pending;
                        try
                        {
                            if (request.MediaType == MediaType.Movie)
                            {
                                var movie = await movies.AddAsync(new AddMovieRequest(request.TmdbId, req.QualityProfileId, req.RootFolderPath,
                                    req.Monitored, req.SearchNow, MinimumAvailability: req.MinimumAvailability), ct);
                                if (req.SearchNow && movie.Monitored)
                                {
                                    var movieId = movie.Id;
                                    commands.Enqueue($"Search: {movie.Title}", async (sp, token) => await sp.GetRequiredService<MovieService>().AutoSearchAsync(movieId, token));
                                }
                            }
                            else
                            {
                                var show = await series.AddAsync(new AddSeriesRequest(request.TmdbId, request.TvdbId, req.QualityProfileId, req.RootFolderPath,
                                    req.Monitor, req.SeasonFolder, req.SearchNow, Title: req.Title), ct);
                                if (req.SearchNow && req.Monitor != MonitorMode.None)
                                {
                                    var seriesId = show.Id;
                                    commands.Enqueue($"Search: {show.Title}", async (sp, token) => await sp.GetRequiredService<SeriesService>().AutoSearchAsync(seriesId, null, null, token));
                                }
                            }
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or MetadataException)
                        {
                            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                        }
                    }

                    libraryId = await LibraryIdAsync(db, request.MediaType, request.TmdbId, request.TvdbId, ct);
                    break;
                }

                case RequestKind.Download:
                {
                    var (resolvedId, problem) = await ApproveDownloadAsync(request, req.SearchNow, processorId, now, db, commands, events, push, ct);
                    if (problem is not null) return problem;
                    libraryId = resolvedId;
                    break;
                }

                case RequestKind.Quality:
                {
                    var (resolvedId, problem) = await ApproveQualityAsync(request, req.QualityProfileId, req.SearchNow, db, commands, events, ct);
                    if (problem is not null) return problem;
                    libraryId = resolvedId;
                    break;
                }

                default:
                    return Results.Problem("Unsupported request kind.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (libraryId is { } inLibrary)
                await MediaSubscriptions.SubscribeAsync(db, [request.RequestedById], request.MediaType, inLibrary, ct);
            request.Status = RequestStatus.Approved;
            request.ProcessedById = processorId;
            request.ProcessedAt = now;
            request.DeclineReason = null;
            request.ResultUnseen = request.RequestedById != request.ProcessedById;
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.RequestsUpdated, null, ct);
            if (request.ResultUnseen && !toldByAdd)
            {
                var profileName = request.QualityProfile?.Name ?? request.QualityProfileName;
                push.Send(RequestPush.Result(request.RequestedById, request.Title, request.Year, approved: true, request.MediaType, libraryId, null,
                    request.Kind, request.SeasonNumber, request.EpisodeNumber, profileName));
            }
            return Results.Ok(await DtoAsync(db, request.Id, Today(time), ct));
        });

        group.MapPost("/{id:int}/decline", async (int id, DeclineMediaRequest? req, HttpContext http, KrakarrDbContext db, IEventHub events,
            IPushNotifier push, TimeProvider time, CancellationToken ct) =>
        {
            var request = await db.MediaRequests.Include(r => r.QualityProfile).FirstOrDefaultAsync(r => r.Id == id, ct);
            if (request is null) return Results.NotFound();
            if (request.Status != RequestStatus.Pending)
                return Results.Problem("Only pending requests can be declined.", statusCode: StatusCodes.Status409Conflict);

            request.Status = RequestStatus.Declined;
            request.ProcessedById = http.User.GetUserId();
            request.ProcessedAt = time.GetUtcNow();
            request.DeclineReason = Truncate(string.IsNullOrWhiteSpace(req?.Reason) ? null : req.Reason.Trim(), 500);
            request.ResultUnseen = request.RequestedById != request.ProcessedById;
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.RequestsUpdated, null, ct);
            if (request.ResultUnseen)
            {
                var profileName = request.QualityProfile?.Name ?? request.QualityProfileName;
                push.Send(RequestPush.Result(request.RequestedById, request.Title, request.Year, approved: false, request.MediaType, null, request.DeclineReason,
                    request.Kind, request.SeasonNumber, request.EpisodeNumber, profileName));
            }
            return Results.Ok(await DtoAsync(db, request.Id, Today(time), ct));
        });

        return app;
    }

    private static async Task<(MediaRequest? Request, IResult? Error)> BuildAddRequestAsync(
        CreateMediaRequest req, int userId, KrakarrDbContext db, ITmdbClient tmdb, ISeriesDiscovery seriesDiscovery, TimeProvider time, CancellationToken ct)
    {
        if (req.TmdbId <= 0)
            return (null, Results.Problem("A movie or series TMDB id is required.", statusCode: StatusCodes.Status400BadRequest));
        if (await PendingAddAsync(db, req.MediaType, req.TmdbId, ct) is { } existing)
            return (null, Results.Problem($"{existing.Title} has already been requested.", statusCode: StatusCodes.Status409Conflict));
        if (await InLibraryAsync(db, req.MediaType, req.TmdbId, null, ct))
            return (null, Results.Problem("This title is already in the library.", statusCode: StatusCodes.Status409Conflict));

        var request = new MediaRequest { Kind = RequestKind.Add, MediaType = req.MediaType, TmdbId = req.TmdbId, Title = string.Empty, RequestedById = userId, RequestedAt = time.GetUtcNow() };
        try
        {
            if (req.MediaType == MediaType.Movie)
            {
                var movie = await tmdb.GetMovieAsync(req.TmdbId, ct);
                (request.Title, request.Year, request.PosterUrl) = (movie.Title, movie.Year, movie.PosterUrl);
            }
            else
            {
                var show = (await seriesDiscovery.DetailsAsync(req.TmdbId, ct)).Show;
                (request.Title, request.Year, request.PosterUrl, request.TvdbId) = (show.Title, show.Year, show.PosterUrl, show.TvdbId);
                if (show.TvdbId is not null && await InLibraryAsync(db, req.MediaType, req.TmdbId, show.TvdbId, ct))
                    return (null, Results.Problem("This title is already in the library.", statusCode: StatusCodes.Status409Conflict));
            }
        }
        catch (MetadataException ex)
        {
            return (null, Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest));
        }

        return (request, null);
    }

    private static async Task<(MediaRequest? Request, IResult? Error)> BuildDownloadRequestAsync(
        CreateMediaRequest req, int userId, KrakarrDbContext db, TimeProvider time, CancellationToken ct)
    {
        if (req.LibraryId is not > 0)
            return (null, Results.Problem("A library title id is required.", statusCode: StatusCodes.Status400BadRequest));
        if (req.QualityProfileId is not null)
            return (null, Results.Problem("Quality profile is not used for download requests.", statusCode: StatusCodes.Status400BadRequest));

        if (req.MediaType == MediaType.Movie)
        {
            if (req.SeasonNumber is not null || req.EpisodeNumber is not null)
                return (null, Results.Problem("Season and episode numbers only apply to series.", statusCode: StatusCodes.Status400BadRequest));

            var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == req.LibraryId.Value, ct);
            if (movie is null) return (null, Results.NotFound());
            if (movie.MovieFileId is not null)
                return (null, Results.Problem($"{movie.Title} is already downloaded.", statusCode: StatusCodes.Status409Conflict));
            if (await db.MediaRequests.AsNoTracking().AnyAsync(r => r.Kind == RequestKind.Download && r.Status == RequestStatus.Pending && r.MovieId == movie.Id, ct))
                return (null, Results.Problem($"A download for {movie.Title} has already been requested.", statusCode: StatusCodes.Status409Conflict));

            return (new MediaRequest
            {
                Kind = RequestKind.Download,
                MediaType = MediaType.Movie,
                TmdbId = movie.TmdbId,
                MovieId = movie.Id,
                Title = movie.Title,
                Year = movie.Year,
                PosterUrl = movie.PosterUrl,
                RequestedById = userId,
                RequestedAt = time.GetUtcNow(),
            }, null);
        }

        if (req.SeasonNumber is not { } seasonNumber || seasonNumber < 0)
            return (null, Results.Problem("A season number is required to request a series download.", statusCode: StatusCodes.Status400BadRequest));

        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == req.LibraryId.Value, ct);
        if (series is null) return (null, Results.NotFound());

        if (req.EpisodeNumber is { } episodeNumber)
        {
            var episode = await db.Episodes.AsNoTracking()
                .FirstOrDefaultAsync(e => e.SeriesId == series.Id && e.SeasonNumber == seasonNumber && e.EpisodeNumber == episodeNumber, ct);
            if (episode is null) return (null, Results.NotFound());
            if (episode.EpisodeFileId is not null)
                return (null, Results.Problem("This episode is already downloaded.", statusCode: StatusCodes.Status409Conflict));
            if (await db.MediaRequests.AsNoTracking().AnyAsync(r => r.Kind == RequestKind.Download && r.Status == RequestStatus.Pending
                    && r.SeriesId == series.Id && r.SeasonNumber == seasonNumber && (r.EpisodeNumber == episodeNumber || r.EpisodeNumber == null), ct))
                return (null, Results.Problem("A download for this episode has already been requested.", statusCode: StatusCodes.Status409Conflict));

            return (new MediaRequest
            {
                Kind = RequestKind.Download,
                MediaType = MediaType.Series,
                TmdbId = series.TmdbId ?? 0,
                TvdbId = series.TvdbId,
                SeriesId = series.Id,
                SeasonNumber = seasonNumber,
                EpisodeNumber = episodeNumber,
                EpisodeTitle = episode.Title,
                Title = series.Title,
                Year = series.Year,
                PosterUrl = series.PosterUrl,
                RequestedById = userId,
                RequestedAt = time.GetUtcNow(),
            }, null);
        }

        var seasonEpisodes = await db.Episodes.AsNoTracking()
            .Where(e => e.SeriesId == series.Id && e.SeasonNumber == seasonNumber)
            .Select(e => e.EpisodeFileId).ToListAsync(ct);
        if (seasonEpisodes.Count == 0) return (null, Results.NotFound());
        if (seasonEpisodes.All(f => f is not null))
            return (null, Results.Problem("Every episode in this season is already downloaded.", statusCode: StatusCodes.Status409Conflict));
        if (await db.MediaRequests.AsNoTracking().AnyAsync(r => r.Kind == RequestKind.Download && r.Status == RequestStatus.Pending
                && r.SeriesId == series.Id && r.SeasonNumber == seasonNumber && r.EpisodeNumber == null, ct))
            return (null, Results.Problem("A download for this season has already been requested.", statusCode: StatusCodes.Status409Conflict));

        return (new MediaRequest
        {
            Kind = RequestKind.Download,
            MediaType = MediaType.Series,
            TmdbId = series.TmdbId ?? 0,
            TvdbId = series.TvdbId,
            SeriesId = series.Id,
            SeasonNumber = seasonNumber,
            Title = series.Title,
            Year = series.Year,
            PosterUrl = series.PosterUrl,
            RequestedById = userId,
            RequestedAt = time.GetUtcNow(),
        }, null);
    }

    private static async Task<(MediaRequest? Request, IResult? Error)> BuildQualityRequestAsync(
        CreateMediaRequest req, int userId, KrakarrDbContext db, TimeProvider time, CancellationToken ct)
    {
        if (req.LibraryId is not > 0)
            return (null, Results.Problem("A library title id is required.", statusCode: StatusCodes.Status400BadRequest));
        if (req.QualityProfileId is not > 0)
            return (null, Results.Problem("A quality profile is required.", statusCode: StatusCodes.Status400BadRequest));
        if (req.SeasonNumber is not null || req.EpisodeNumber is not null)
            return (null, Results.Problem("Quality requests apply to the whole movie or series.", statusCode: StatusCodes.Status400BadRequest));

        var profile = await db.QualityProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == req.QualityProfileId.Value, ct);
        if (profile is null)
            return (null, Results.Problem("Quality profile not found.", statusCode: StatusCodes.Status400BadRequest));

        if (req.MediaType == MediaType.Movie)
        {
            var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == req.LibraryId.Value, ct);
            if (movie is null) return (null, Results.NotFound());
            if (movie.QualityProfileId == profile.Id)
                return (null, Results.Problem($"{movie.Title} already uses {profile.Name}.", statusCode: StatusCodes.Status409Conflict));
            if (await db.MediaRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Kind == RequestKind.Quality && r.Status == RequestStatus.Pending && r.MovieId == movie.Id, ct) is { } existing)
                return (null, Results.Problem($"Another quality ({existing.QualityProfileName ?? "pending"}) has already been requested for {movie.Title}.", statusCode: StatusCodes.Status409Conflict));

            return (new MediaRequest
            {
                Kind = RequestKind.Quality,
                MediaType = MediaType.Movie,
                TmdbId = movie.TmdbId,
                MovieId = movie.Id,
                QualityProfileId = profile.Id,
                QualityProfileName = profile.Name,
                Title = movie.Title,
                Year = movie.Year,
                PosterUrl = movie.PosterUrl,
                RequestedById = userId,
                RequestedAt = time.GetUtcNow(),
            }, null);
        }

        var series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == req.LibraryId.Value, ct);
        if (series is null) return (null, Results.NotFound());
        if (series.QualityProfileId == profile.Id)
            return (null, Results.Problem($"{series.Title} already uses {profile.Name}.", statusCode: StatusCodes.Status409Conflict));
        if (await db.MediaRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Kind == RequestKind.Quality && r.Status == RequestStatus.Pending && r.SeriesId == series.Id, ct) is { } existingSeries)
            return (null, Results.Problem($"Another quality ({existingSeries.QualityProfileName ?? "pending"}) has already been requested for {series.Title}.", statusCode: StatusCodes.Status409Conflict));

        return (new MediaRequest
        {
            Kind = RequestKind.Quality,
            MediaType = MediaType.Series,
            TmdbId = series.TmdbId ?? 0,
            TvdbId = series.TvdbId,
            SeriesId = series.Id,
            QualityProfileId = profile.Id,
            QualityProfileName = profile.Name,
            Title = series.Title,
            Year = series.Year,
            PosterUrl = series.PosterUrl,
            RequestedById = userId,
            RequestedAt = time.GetUtcNow(),
        }, null);
    }

    private static async Task<(int? LibraryId, IResult? Problem)> ApproveDownloadAsync(
        MediaRequest request, bool searchNow, int? processorId, DateTimeOffset now,
        KrakarrDbContext db, ICommandQueue commands, IEventHub events, IPushNotifier push, CancellationToken ct)
    {
        if (request.MediaType == MediaType.Movie)
        {
            var movie = await FindMovieAsync(db, request, ct);
            if (movie is null)
                return (null, Results.Problem("This movie is no longer in the library.", statusCode: StatusCodes.Status400BadRequest));

            request.MovieId = movie.Id;
            if (!movie.Monitored)
            {
                movie.Monitored = true;
                await db.SaveChangesAsync(ct);
                await events.PublishAsync(EventNames.MovieUpdated, new { movie.Id }, ct);
            }

            if (searchNow && movie.MovieFileId is null)
            {
                var movieId = movie.Id;
                commands.Enqueue($"Search: {movie.Title}", async (sp, token) => await sp.GetRequiredService<MovieService>().AutoSearchAsync(movieId, token));
            }

            return (movie.Id, null);
        }

        var show = await FindSeriesAsync(db, request, ct);
        if (show is null)
            return (null, Results.Problem("This series is no longer in the library.", statusCode: StatusCodes.Status400BadRequest));
        request.SeriesId = show.Id;

        if (request.SeasonNumber is not { } seasonNumber)
            return (null, Results.Problem("Season number is missing on this download request.", statusCode: StatusCodes.Status400BadRequest));

        if (request.EpisodeNumber is { } episodeNumber)
        {
            var episode = await db.Episodes.FirstOrDefaultAsync(e => e.SeriesId == show.Id && e.SeasonNumber == seasonNumber && e.EpisodeNumber == episodeNumber, ct);
            if (episode is null)
                return (null, Results.Problem("This episode is no longer in the library.", statusCode: StatusCodes.Status400BadRequest));

            var changed = false;
            if (!show.Monitored) { show.Monitored = true; changed = true; }
            if (!episode.Monitored) { episode.Monitored = true; changed = true; }
            if (changed)
            {
                await db.SaveChangesAsync(ct);
                await events.PublishAsync(EventNames.SeriesUpdated, new { show.Id }, ct);
            }

            if (searchNow && episode.EpisodeFileId is null)
            {
                var seriesId = show.Id;
                var episodeId = episode.Id;
                commands.Enqueue($"Search: {show.Title} S{seasonNumber:D2}E{episodeNumber:D2}",
                    async (sp, token) => await sp.GetRequiredService<SeriesService>().AutoSearchAsync(seriesId, null, [episodeId], token));
            }

            return (show.Id, null);
        }

        var season = await db.Seasons.FirstOrDefaultAsync(s => s.SeriesId == show.Id && s.SeasonNumber == seasonNumber, ct);
        var episodes = await db.Episodes.Where(e => e.SeriesId == show.Id && e.SeasonNumber == seasonNumber).ToListAsync(ct);
        if (season is null && episodes.Count == 0)
            return (null, Results.Problem("This season is no longer in the library.", statusCode: StatusCodes.Status400BadRequest));

        var seasonChanged = false;
        if (!show.Monitored) { show.Monitored = true; seasonChanged = true; }
        if (season is not null && !season.Monitored) { season.Monitored = true; seasonChanged = true; }
        foreach (var ep in episodes.Where(e => e.EpisodeFileId is null && !e.Monitored))
        {
            ep.Monitored = true;
            seasonChanged = true;
        }
        if (seasonChanged)
        {
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.SeriesUpdated, new { show.Id }, ct);
        }

        // Approving a whole season also covers any pending single-episode download requests in that season.
        var covered = await db.MediaRequests.Where(r => r.Id != request.Id && r.Kind == RequestKind.Download
            && r.Status == RequestStatus.Pending && r.SeriesId == show.Id && r.SeasonNumber == seasonNumber && r.EpisodeNumber != null).ToListAsync(ct);
        if (covered.Count > 0)
        {
            await MediaSubscriptions.SubscribeAsync(db, covered.Select(r => r.RequestedById).Distinct().ToList(), MediaType.Series, show.Id, ct);
            foreach (var c in covered)
            {
                c.Status = RequestStatus.Approved;
                c.ProcessedById = processorId;
                c.ProcessedAt = now;
                c.DeclineReason = null;
                c.ResultUnseen = c.RequestedById != processorId;
                if (c.ResultUnseen)
                {
                    push.Send(RequestPush.Result(c.RequestedById, c.Title, c.Year, approved: true, MediaType.Series, show.Id, null,
                        RequestKind.Download, c.SeasonNumber, c.EpisodeNumber));
                }
            }
        }

        if (searchNow)
        {
            var seriesId = show.Id;
            var label = seasonNumber == 0 ? "Specials" : $"Season {seasonNumber}";
            commands.Enqueue($"Search: {show.Title} {label}",
                async (sp, token) => await sp.GetRequiredService<SeriesService>().AutoSearchAsync(seriesId, seasonNumber, null, token));
        }

        return (show.Id, null);
    }

    private static async Task<(int? LibraryId, IResult? Problem)> ApproveQualityAsync(
        MediaRequest request, int requestedProfileId, bool searchNow,
        KrakarrDbContext db, ICommandQueue commands, IEventHub events, CancellationToken ct)
    {
        var profileId = requestedProfileId > 0 ? requestedProfileId : request.QualityProfileId ?? 0;
        var profile = await db.QualityProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == profileId, ct);
        if (profile is null)
            return (null, Results.Problem("Quality profile not found.", statusCode: StatusCodes.Status400BadRequest));

        request.QualityProfileId = profile.Id;
        request.QualityProfileName = profile.Name;
        request.QualityProfile = null;

        if (request.MediaType == MediaType.Movie)
        {
            var movie = await FindMovieAsync(db, request, ct);
            if (movie is null)
                return (null, Results.Problem("This movie is no longer in the library.", statusCode: StatusCodes.Status400BadRequest));

            request.MovieId = movie.Id;
            if (movie.QualityProfileId != profile.Id)
            {
                movie.QualityProfileId = profile.Id;
                await db.SaveChangesAsync(ct);
                await events.PublishAsync(EventNames.MovieUpdated, new { movie.Id }, ct);
            }

            if (searchNow)
            {
                var movieId = movie.Id;
                commands.Enqueue($"Search: {movie.Title}", async (sp, token) => await sp.GetRequiredService<MovieService>().AutoSearchAsync(movieId, token));
            }

            return (movie.Id, null);
        }

        var show = await FindSeriesAsync(db, request, ct);
        if (show is null)
            return (null, Results.Problem("This series is no longer in the library.", statusCode: StatusCodes.Status400BadRequest));

        request.SeriesId = show.Id;
        if (show.QualityProfileId != profile.Id)
        {
            show.QualityProfileId = profile.Id;
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.SeriesUpdated, new { show.Id }, ct);
        }

        if (searchNow)
        {
            var seriesId = show.Id;
            commands.Enqueue($"Search: {show.Title}", async (sp, token) => await sp.GetRequiredService<SeriesService>().AutoSearchAsync(seriesId, null, null, token));
        }

        return (show.Id, null);
    }

    /// <summary>Missing with no files, Available once <paramref name="withFile"/> reaches the target, Partial in between.
    /// A zero target counts as reached only when <paramref name="allowZeroTarget"/> is set.</summary>
    private static RequestAvailability SeriesAvailability(int withFile, int target, bool allowZeroTarget = false)
    {
        if (withFile == 0) return RequestAvailability.Missing;
        return (target > 0 || allowZeroTarget) && withFile >= target ? RequestAvailability.Available : RequestAvailability.Partial;
    }

    private static Task<Movie?> FindMovieAsync(KrakarrDbContext db, MediaRequest request, CancellationToken ct)
    {
        if (request.MovieId is { } id) return db.Movies.FirstOrDefaultAsync(m => m.Id == id, ct);
        return request.TmdbId > 0
            ? db.Movies.FirstOrDefaultAsync(m => m.TmdbId == request.TmdbId, ct)
            : Task.FromResult<Movie?>(null);
    }

    private static Task<Core.Domain.Series?> FindSeriesAsync(KrakarrDbContext db, MediaRequest request, CancellationToken ct) =>
        request.SeriesId is { } id
            ? db.Series.FirstOrDefaultAsync(s => s.Id == id, ct)
            : db.Series.FirstOrDefaultAsync(s => (request.TmdbId > 0 && s.TmdbId == request.TmdbId) || (request.TvdbId != null && s.TvdbId == request.TvdbId), ct);

    private static bool IsStaff(HttpContext http) => http.User.GetRole() is UserRole.Admin or UserRole.Manager;

    /// <summary>Staff see every request; plain users only their own.</summary>
    private static IQueryable<MediaRequest> Visible(IQueryable<MediaRequest> query, HttpContext http)
    {
        if (IsStaff(http)) return query;
        var userId = http.User.GetUserId() ?? -1;
        return query.Where(r => r.RequestedById == userId);
    }

    private static Task<MediaRequest?> PendingAddAsync(KrakarrDbContext db, MediaType type, int tmdbId, CancellationToken ct) =>
        db.MediaRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Kind == RequestKind.Add && r.MediaType == type && r.TmdbId == tmdbId && r.Status == RequestStatus.Pending, ct);

    private static Task<bool> InLibraryAsync(KrakarrDbContext db, MediaType type, int tmdbId, int? tvdbId, CancellationToken ct) =>
        type == MediaType.Movie
            ? db.Movies.AnyAsync(m => m.TmdbId == tmdbId, ct)
            : db.Series.AnyAsync(s => s.TmdbId == tmdbId || (tvdbId != null && s.TvdbId == tvdbId), ct);

    private static Task<int?> LibraryIdAsync(KrakarrDbContext db, MediaType type, int tmdbId, int? tvdbId, CancellationToken ct) =>
        type == MediaType.Movie
            ? db.Movies.Where(m => m.TmdbId == tmdbId).Select(m => (int?)m.Id).FirstOrDefaultAsync(ct)
            : db.Series.Where(s => s.TmdbId == tmdbId || (tvdbId != null && s.TvdbId == tvdbId)).Select(s => (int?)s.Id).FirstOrDefaultAsync(ct);

    private static DateOnly Today(TimeProvider time) => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    private static string? Truncate(string? value, int max) => value is { Length: var n } && n > max ? value[..max] : value;

    private static IQueryable<MediaRequestDto> Project(IQueryable<MediaRequest> query) =>
        query.Select(r => new MediaRequestDto(
            r.Id,
            r.Kind,
            r.MediaType,
            r.TmdbId,
            r.TvdbId,
            r.Title,
            r.Year,
            r.PosterUrl,
            r.Status,
            r.RequestedById,
            r.RequestedBy!.Username,
            r.RequestedAt,
            r.ProcessedBy!.Username,
            r.ProcessedAt,
            r.DeclineReason,
            r.MediaType == MediaType.Movie ? r.MovieId : r.SeriesId,
            null,
            r.SeasonNumber,
            r.EpisodeNumber,
            r.EpisodeTitle,
            r.QualityProfileId,
            r.QualityProfile != null ? r.QualityProfile.Name : r.QualityProfileName));

    private static async Task<MediaRequestDto> DtoAsync(KrakarrDbContext db, int id, DateOnly today, CancellationToken ct)
    {
        var rows = await Project(db.MediaRequests.AsNoTracking().Where(r => r.Id == id)).ToListAsync(ct);
        return (await WithAvailabilityAsync(db, rows, today, ct))[0];
    }

    /// <summary>Links each request to its library title and how much of it is downloaded, with batched queries.</summary>
    private static async Task<IReadOnlyList<MediaRequestDto>> WithAvailabilityAsync(KrakarrDbContext db, IReadOnlyList<MediaRequestDto> rows, DateOnly today, CancellationToken ct)
    {
        if (rows.Count == 0) return rows;

        var movieLibIds = rows.Where(r => r.MediaType == MediaType.Movie && r.LibraryId is not null).Select(r => r.LibraryId!.Value).Distinct().ToList();
        var movieTmdbIds = rows.Where(r => r.MediaType == MediaType.Movie && r.TmdbId > 0).Select(r => r.TmdbId).Distinct().ToList();
        var movies = movieLibIds.Count == 0 && movieTmdbIds.Count == 0
            ? []
            : await db.Movies.AsNoTracking()
                .Where(m => movieLibIds.Contains(m.Id) || movieTmdbIds.Contains(m.TmdbId))
                .Select(m => new { m.TmdbId, m.Id, HasFile = m.MovieFileId != null })
                .ToListAsync(ct);

        var showLibIds = rows.Where(r => r.MediaType == MediaType.Series && r.LibraryId is not null).Select(r => r.LibraryId!.Value).Distinct().ToList();
        var showTmdb = rows.Where(r => r.MediaType == MediaType.Series && r.TmdbId > 0).Select(r => (int?)r.TmdbId).Distinct().ToList();
        var showTvdb = rows.Where(r => r.MediaType == MediaType.Series && r.TvdbId != null).Select(r => r.TvdbId).Distinct().ToList();
        var shows = showLibIds.Count == 0 && showTmdb.Count == 0 && showTvdb.Count == 0
            ? []
            : await db.Series.AsNoTracking()
                .Where(s => showLibIds.Contains(s.Id) || showTmdb.Contains(s.TmdbId) || showTvdb.Contains(s.TvdbId))
                .Select(s => new
                {
                    s.Id,
                    s.TmdbId,
                    s.TvdbId,
                    Aired = db.Episodes.Count(e => e.SeriesId == s.Id && e.SeasonNumber > 0 && e.AirDate != null && e.AirDate <= today),
                    WithFile = db.Episodes.Count(e => e.SeriesId == s.Id && e.SeasonNumber > 0 && e.AirDate != null && e.AirDate <= today && e.EpisodeFileId != null),
                })
                .ToListAsync(ct);

        // For series Download requests (season or episode scoped), load just the referenced seasons' episodes in one query.
        var scopedSeriesIds = rows.Where(r => r.Kind == RequestKind.Download && r.MediaType == MediaType.Series && r.SeasonNumber is not null)
            .Select(r => r.LibraryId ?? shows.FirstOrDefault(x => (r.TmdbId > 0 && x.TmdbId == r.TmdbId) || (r.TvdbId != null && x.TvdbId == r.TvdbId))?.Id)
            .OfType<int>().Distinct().ToList();
        var scopedEpisodes = scopedSeriesIds.Count == 0
            ? []
            : await db.Episodes.AsNoTracking()
                .Where(e => scopedSeriesIds.Contains(e.SeriesId))
                .Select(e => new { e.SeriesId, e.SeasonNumber, e.EpisodeNumber, HasFile = e.EpisodeFileId != null, Aired = e.AirDate != null && e.AirDate <= today })
                .ToListAsync(ct);

        return rows.Select(r =>
        {
            if (r.MediaType == MediaType.Movie)
            {
                var m = (r.LibraryId is { } libId ? movies.FirstOrDefault(x => x.Id == libId) : null)
                    ?? (r.TmdbId > 0 ? movies.FirstOrDefault(x => x.TmdbId == r.TmdbId) : null);
                if (m is null) return r with { LibraryId = null, Availability = null };
                if (r.Kind == RequestKind.Quality) return r with { LibraryId = m.Id, Availability = null };
                return r with { LibraryId = m.Id, Availability = m.HasFile ? RequestAvailability.Available : RequestAvailability.Missing };
            }

            var s = (r.LibraryId is { } sLibId ? shows.FirstOrDefault(x => x.Id == sLibId) : null)
                ?? (r.TmdbId > 0 ? shows.FirstOrDefault(x => x.TmdbId == r.TmdbId) : null)
                ?? (r.TvdbId is not null ? shows.FirstOrDefault(x => x.TvdbId == r.TvdbId) : null);
            if (s is null) return r with { LibraryId = null, Availability = null };
            if (r.Kind == RequestKind.Quality)
                return r with { LibraryId = s.Id, Availability = null };

            if (r.Kind == RequestKind.Download && r.SeasonNumber is { } seasonNum)
            {
                if (r.EpisodeNumber is { } epNum)
                {
                    var ep = scopedEpisodes.FirstOrDefault(e => e.SeriesId == s.Id && e.SeasonNumber == seasonNum && e.EpisodeNumber == epNum);
                    if (ep is null) return r with { LibraryId = s.Id, Availability = RequestAvailability.Missing };
                    return r with { LibraryId = s.Id, Availability = ep.HasFile ? RequestAvailability.Available : RequestAvailability.Missing };
                }

                var seasonEps = scopedEpisodes.Where(e => e.SeriesId == s.Id && e.SeasonNumber == seasonNum).ToList();
                var withFile = seasonEps.Count(e => e.HasFile);
                var target = seasonEps.Any(e => e.Aired) ? seasonEps.Count(e => e.Aired) : seasonEps.Count;
                var seasonAvail = SeriesAvailability(withFile, target);
                return r with { LibraryId = s.Id, Availability = seasonAvail };
            }

            var availability = SeriesAvailability(s.WithFile, s.Aired, allowZeroTarget: true);
            return r with { LibraryId = s.Id, Availability = availability };
        }).ToList();
    }
}
