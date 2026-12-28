using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Core.Notifications;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Host.Auth;
using Krakarr.Host.Integrations;
using Krakarr.Media.Files;
using Krakarr.Movies;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Watched;

/// <summary>A movie played to the end by <see cref="Viewer"/> (a Krakarr user, or null for the default media server account).</summary>
public sealed record WatchedPlay(int? Viewer, int MovieId, DateTimeOffset Played);

/// <summary>
/// Finds downloaded movies that were watched and records a <see cref="WatchedMovie"/> for each, which puts the "delete,
/// keep or remind me later" question in the bell. A requested movie counts as watched once its requester played it to
/// the end (on the media server account linked to them, see <see cref="PlayStatusService"/>); a movie nobody requested,
/// once the default account did. Plays from before the file was imported are ignored (an older copy).
/// </summary>
public sealed class WatchedMovieDetector(KrakarrDbContext db, ISettingsService settings, PlayStatusService playStatus, IEventHub events, TimeProvider time)
{
    public async Task<int> DetectAsync(CancellationToken ct)
    {
        if (!(await settings.GetAsync<WatchedMovieSettings>(ct)).Enabled) return 0;

        // Whose plays to read: the default account, plus requesters of downloaded movies not asked about yet (bounded by the users).
        var requesters = await db.MediaRequests.AsNoTracking()
            .Where(r => r.Kind == RequestKind.Add && r.MediaType == MediaType.Movie && r.Status == RequestStatus.Approved && r.MovieId != null
                && r.Movie!.MovieFileId != null && !db.WatchedMovies.Any(w => w.MovieId == r.MovieId))
            .Select(r => r.RequestedById).Distinct().ToListAsync(ct);

        var plays = new List<WatchedPlay>();
        foreach (var viewer in requesters.Select(id => (int?)id).Prepend(null))
        {
            var recent = await playStatus.RecentlyPlayedAsync(viewer, PlayStatusService.RecentPlaysPerServer, ct);
            if (!recent.Enabled) return 0; // no media server reports play status
            plays.AddRange(recent.Items.Where(i => i.MediaType == MediaType.Movie && i.Finished).Select(i => new WatchedPlay(viewer, i.Id, i.Date)));
        }

        return await RecordAsync(plays, ct);
    }

    /// <summary>Records the movies among <paramref name="plays"/> that count as watched; returns how many were new.</summary>
    public async Task<int> RecordAsync(IReadOnlyCollection<WatchedPlay> plays, CancellationToken ct)
    {
        if (plays.Count == 0) return 0;
        var ids = plays.Select(p => p.MovieId).Distinct().ToList();
        var movies = await db.Movies.AsNoTracking()
            .Where(m => ids.Contains(m.Id) && m.MovieFileId != null && !db.WatchedMovies.Any(w => w.MovieId == m.Id))
            .Select(m => new { m.Id, Imported = m.MovieFile!.DateAdded })
            .ToListAsync(ct);
        if (movies.Count == 0) return 0;

        var found = movies.Select(m => m.Id).ToList();
        var requests = await db.MediaRequests.AsNoTracking()
            .Where(r => r.Kind == RequestKind.Add && r.MediaType == MediaType.Movie && r.Status == RequestStatus.Approved
                && r.MovieId != null && found.Contains(r.MovieId.Value))
            .OrderBy(r => r.Id)
            .Select(r => new { MovieId = r.MovieId!.Value, r.RequestedById })
            .ToListAsync(ct);
        // The first request of a movie is the one that brought it in.
        var requesterOf = requests.GroupBy(r => r.MovieId).ToDictionary(g => g.Key, g => (int?)g.First().RequestedById);

        var now = time.GetUtcNow();
        var added = 0;
        foreach (var movie in movies)
        {
            var requester = requesterOf.GetValueOrDefault(movie.Id);
            var play = plays.Where(p => p.MovieId == movie.Id && p.Viewer == requester && p.Played >= movie.Imported).MaxBy(p => p.Played);
            if (play is null) continue;
            db.WatchedMovies.Add(new WatchedMovie
            {
                MovieId = movie.Id,
                RequestedById = requester,
                Status = WatchedMovieStatus.Pending,
                WatchedAt = play.Played,
                DetectedAt = now,
            });
            added++;
        }

        if (added == 0) return 0;
        await db.SaveChangesAsync(ct);
        await events.PublishAsync(EventNames.NotificationsUpdated, null, ct);
        return added;
    }
}

/// <summary>Looks for watched movies every half hour while <see cref="WatchedMovieSettings.Enabled"/> is on.</summary>
public sealed class WatchedMovieTask(WatchedMovieDetector detector, ISettingsService settings) : IScheduledTask
{
    public string Name => "Watched movies";

    /// <summary>Often enough that the media servers' recent plays (a few dozen per account) don't scroll past a movie.</summary>
    public TimeSpan Interval => TimeSpan.FromMinutes(30);

    public TimeSpan InitialDelay => TimeSpan.FromMinutes(2);

    public async ValueTask<TimeSpan?> GetIntervalAsync(CancellationToken cancellationToken) =>
        (await settings.GetAsync<WatchedMovieSettings>(cancellationToken)).Enabled ? Interval : null;

    public Task ExecuteAsync(CancellationToken cancellationToken) => detector.DetectAsync(cancellationToken);
}

/// <summary>
/// Requesters: their watched movies waiting for an answer. Staff: every watched movie waiting for an answer, and the
/// deletions plain users asked for that need confirming. "Remind me later" hides a movie until its date, which then
/// becomes the notification's date so that it comes back even if the bell was cleared.
/// </summary>
public sealed class WatchedMovieNotificationSource(KrakarrDbContext db, ISettingsService settings, TimeProvider time) : INotificationSource
{
    public async Task<IReadOnlyList<Notification>> GetAsync(NotificationContext context, CancellationToken ct = default)
    {
        if (context.UserId is not { } userId || !(await settings.GetAsync<WatchedMovieSettings>(ct)).Enabled) return [];
        var now = time.GetUtcNow();
        var result = new List<Notification>(2);

        var due = WatchedMovieEndpoints.Live(db).Where(w => w.Status == WatchedMovieStatus.Pending && (w.RemindAt == null || w.RemindAt <= now));
        if (!context.IsStaff) due = due.Where(w => w.RequestedById == userId);
        if (await SummaryAsync(due.Select(w => new TitleRow { Date = w.RemindAt ?? w.DetectedAt, Title = w.Movie!.Title }), ct) is { } pending)
        {
            var n = pending.Count;
            result.Add(new Notification("watched.pending", "movie",
                n == 1 ? "You watched a movie: delete it?" : $"{n} watched movies: delete them?",
                pending.Message, "/watched", n, Date: pending.Date));
        }

        if (context.IsStaff)
        {
            var awaiting = WatchedMovieEndpoints.Live(db).Where(w => w.Status == WatchedMovieStatus.AwaitingApproval);
            if (await SummaryAsync(awaiting.Select(w => new TitleRow { Date = w.DeletionRequestedAt ?? w.DetectedAt, Title = w.Movie!.Title }), ct) is { } approval)
            {
                var n = approval.Count;
                result.Add(new Notification("watched.approval", "movie",
                    n == 1 ? "1 watched movie to confirm deleting" : $"{n} watched movies to confirm deleting",
                    approval.Message, "/watched", n, Date: approval.Date));
            }
        }

        return result;
    }

    private sealed record Summary(int Count, DateTimeOffset Date, string Message);

    private static async Task<Summary?> SummaryAsync(IQueryable<TitleRow> rows, CancellationToken ct)
    {
        var count = await rows.CountAsync(ct);
        if (count == 0) return null;
        var latest = await rows.OrderByDescending(r => r.Date).Take(Endpoints.ReleaseNotificationSource.NamedTitles).ToListAsync(ct);
        return new Summary(count, latest[0].Date, Endpoints.ReleaseNotificationSource.Summarize(latest.Select(r => r.Title).ToList(), count));
    }

    private sealed class TitleRow
    {
        public DateTimeOffset Date { get; init; }
        public string Title { get; init; } = string.Empty;
    }
}

/// <summary>A watched movie waiting for an answer, as the Watched page lists it.</summary>
/// <param name="Snoozed">"Remind me later" was picked and <paramref name="RemindAt"/> is still ahead.</param>
public sealed record WatchedMovieDto(
    int Id,
    int MovieId,
    string Title,
    int Year,
    string? PosterUrl,
    WatchedMovieStatus Status,
    int? RequestedById,
    string? RequestedBy,
    DateTimeOffset WatchedAt,
    DateTimeOffset? RemindAt,
    bool Snoozed,
    string? DeletionRequestedBy,
    DateTimeOffset? DeletionRequestedAt);

/// <param name="RequireApproval">A plain user's "Delete" waits for staff (<see cref="WatchedMovieSettings.RequireApproval"/>).</param>
/// <param name="RemindAfterDays">Days "Remind me later" waits.</param>
public sealed record WatchedMoviePage(bool Enabled, bool RequireApproval, int RemindAfterDays, IReadOnlyList<WatchedMovieDto> Results, int Total);

/// <summary>What an answer did: <c>Deleted</c>, <c>AwaitingApproval</c>, <c>Kept</c> or <c>Snoozed</c>.</summary>
public sealed record WatchedMovieResult(string Outcome, DateTimeOffset? RemindAt = null);

/// <summary>The services that deleting a watched movie needs, bound with [AsParameters].</summary>
public sealed record WatchedMovieDeletionServices(KrakarrDbContext Db, ISettingsService Settings, ITorrentEngine Engine,
    Krakarr.Core.MediaServers.IMediaServerNotifier MediaServers, IEventHub Events, TimeProvider Time);

/// <summary>
/// The answers to "you watched this movie: delete it?". Open to every user (see <c>RoleAccess</c>): requesters answer
/// for the movies they requested, staff for every movie. With <see cref="WatchedMovieSettings.RequireApproval"/>, a
/// plain user's "Delete" only asks staff, who confirm it with their own "Delete" or turn it down with "Keep".
/// </summary>
public static class WatchedMovieEndpoints
{
    /// <summary>Rows listed at most; the oldest beyond it wait until the first ones are answered.</summary>
    internal const int MaxListed = 500;

    public static IServiceCollection AddKrakarrWatchedMovies(this IServiceCollection services)
    {
        services.AddScoped<WatchedMovieDetector>();
        services.AddScheduledTask<WatchedMovieTask>();
        services.AddScoped<INotificationSource, WatchedMovieNotificationSource>();
        return services;
    }

    /// <summary>Questions still open: not kept, and about a movie that still has its file.</summary>
    internal static IQueryable<WatchedMovie> Live(KrakarrDbContext db) =>
        db.WatchedMovies.AsNoTracking().Where(w => w.Status != WatchedMovieStatus.Kept && w.Movie!.MovieFileId != null);

    public static IEndpointRouteBuilder MapWatchedMovieEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/watched").WithTags("Watched movies");

        group.MapGet("/", ListAsync);

        // Read by every page load to know whether the navigation lists watched movies, so without querying them.
        group.MapGet("/enabled", async (ISettingsService settings, CancellationToken ct) =>
            new { (await settings.GetAsync<WatchedMovieSettings>(ct)).Enabled });

        // Delete: staff (and every requester when approval isn't required) delete the movie and its files; otherwise the
        // requester's answer waits for staff.
        group.MapPost("/{id:int}/delete", DeleteAsync);

        // Keep: never ask again. Staff use it to turn down a deletion; requesters to withdraw theirs.
        group.MapPost("/{id:int}/keep", KeepAsync);

        // Remind me later: ask again after the configured number of days. A deletion waiting for staff stays as it is.
        group.MapPost("/{id:int}/remind", RemindAsync);

        return app;
    }

    private static async Task<IResult> ListAsync(HttpContext http, KrakarrDbContext db, ISettingsService settings, TimeProvider time, CancellationToken ct)
    {
        var options = await settings.GetAsync<WatchedMovieSettings>(ct);
        var query = Visible(Live(db), http);
        var total = await query.CountAsync(ct);
        var now = time.GetUtcNow();
        var rows = await query
            .OrderBy(w => w.Status == WatchedMovieStatus.AwaitingApproval ? 0 : 1).ThenByDescending(w => w.WatchedAt).ThenByDescending(w => w.Id)
            .Take(MaxListed)
            .Select(w => new WatchedMovieDto(w.Id, w.MovieId, w.Movie!.Title, w.Movie.Year, w.Movie.PosterUrl, w.Status,
                w.RequestedById, w.RequestedBy != null ? w.RequestedBy.Username : null, w.WatchedAt, w.RemindAt, w.RemindAt != null && w.RemindAt > now,
                w.DeletionRequestedBy != null ? w.DeletionRequestedBy.Username : null, w.DeletionRequestedAt))
            .ToListAsync(ct);
        return Results.Ok(new WatchedMoviePage(options.Enabled, options.RequireApproval, options.RemindAfterDays, rows, total));
    }

    private static async Task<IResult> DeleteAsync(int id, HttpContext http, [AsParameters] WatchedMovieDeletionServices services,
        ILogger<WatchedMovie> logger, CancellationToken ct)
    {
        var (db, settings, engine, mediaServers, events, time) = services;
        if (await FindAsync(db, id, http, ct) is not { } watched) return Results.NotFound();
        var userId = http.User.GetUserId();
        var staff = http.User.GetRole() is UserRole.Admin or UserRole.Manager;
        if (!staff && (await settings.GetAsync<WatchedMovieSettings>(ct)).RequireApproval)
        {
            if (watched.Status == WatchedMovieStatus.AwaitingApproval) return Results.Ok(new WatchedMovieResult("AwaitingApproval"));
            watched.Status = WatchedMovieStatus.AwaitingApproval;
            watched.DeletionRequestedById = userId;
            watched.DeletionRequestedAt = time.GetUtcNow();
            watched.RemindAt = null;
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.NotificationsUpdated, null, ct);
            return Results.Ok(new WatchedMovieResult("AwaitingApproval"));
        }

        var movie = await db.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == watched.MovieId, ct);
        if (movie is null) return Results.NotFound();
        var bin = RecycleBin.From(await settings.GetAsync<MediaManagementSettings>(ct));
        if (await MovieEndpoints.DeleteAsync(db, engine, mediaServers, bin, movie, deleteFiles: true, ct) is { } error)
            return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
        await MovieService.PruneCollectionsAsync(db, ct);
        logger.LogInformation("Deleted watched movie {Title} ({Year}) for user {UserId}", movie.Title, movie.Year, userId);
        await events.PublishAsync(EventNames.MovieUpdated, new { movie.Id }, ct);
        await events.PublishAsync(EventNames.NotificationsUpdated, null, ct);
        return Results.Ok(new WatchedMovieResult("Deleted"));
    }

    private static async Task<IResult> KeepAsync(int id, HttpContext http, KrakarrDbContext db, IEventHub events, CancellationToken ct)
    {
        if (await FindAsync(db, id, http, ct) is not { } watched) return Results.NotFound();
        watched.Status = WatchedMovieStatus.Kept;
        watched.RemindAt = null;
        await db.SaveChangesAsync(ct);
        await events.PublishAsync(EventNames.NotificationsUpdated, null, ct);
        return Results.Ok(new WatchedMovieResult("Kept"));
    }

    private static async Task<IResult> RemindAsync(int id, HttpContext http, KrakarrDbContext db, ISettingsService settings, IEventHub events, TimeProvider time,
        CancellationToken ct)
    {
        if (await FindAsync(db, id, http, ct) is not { } watched) return Results.NotFound();
        if (watched.Status != WatchedMovieStatus.Pending)
            return Results.Problem("Its deletion is waiting for approval: delete or keep it instead.", statusCode: StatusCodes.Status409Conflict);
        var days = Math.Clamp((await settings.GetAsync<WatchedMovieSettings>(ct)).RemindAfterDays, 1, WatchedMovieSettings.MaxRemindAfterDays);
        watched.RemindAt = time.GetUtcNow().AddDays(days);
        await db.SaveChangesAsync(ct);
        await events.PublishAsync(EventNames.NotificationsUpdated, null, ct);
        return Results.Ok(new WatchedMovieResult("Snoozed", watched.RemindAt));
    }

    /// <summary>Staff see every question; anyone else only those about the movies they requested (the API key, none).</summary>
    private static IQueryable<WatchedMovie> Visible(IQueryable<WatchedMovie> query, HttpContext http)
    {
        if (http.User.GetRole() is UserRole.Admin or UserRole.Manager) return query;
        var userId = http.User.GetUserId();
        return userId is null ? query.Where(_ => false) : query.Where(w => w.RequestedById == userId);
    }

    /// <summary>The open question <paramref name="id"/>, tracked, if the caller may answer it.</summary>
    private static Task<WatchedMovie?> FindAsync(KrakarrDbContext db, int id, HttpContext http, CancellationToken ct)
    {
        var tracked = db.WatchedMovies.Where(w => w.Id == id && w.Status != WatchedMovieStatus.Kept && w.Movie!.MovieFileId != null);
        return Visible(tracked, http).FirstOrDefaultAsync(ct);
    }
}
