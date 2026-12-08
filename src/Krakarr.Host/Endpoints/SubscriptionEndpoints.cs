using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Auth;
using Krakarr.Series;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Endpoints;

/// <summary>A library title the caller follows.</summary>
public sealed record SubscriptionDto(MediaType MediaType, int LibraryId, string Title, int Year, string? PosterUrl, DateTimeOffset SubscribedAt);

/// <summary>Whether the caller follows a title, and (for staff) who does.</summary>
public sealed record SubscriptionState(bool Subscribed, IReadOnlyList<string>? Subscribers);

public sealed record SubscriberDto(int Id, string Username, int Count);

/// <summary>Follow or unfollow several library titles of one type at once (table view multi-selection).</summary>
public sealed record BulkSubscriptionRequest(MediaType MediaType, IReadOnlyList<int> Ids, bool Subscribed);

/// <summary>
/// Users subscribe to library movies and series to see them in their calendar and "My titles" filters. Every
/// signed-in user manages their own subscriptions; listing who follows what is for staff (<see cref="RoleAccess"/>).
/// </summary>
public static class SubscriptionEndpoints
{
    public static IEndpointRouteBuilder MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/subscriptions").WithTags("Subscriptions");

        // The caller's subscriptions, newest first. Bounded by MediaSubscriptions.MaxPerUser.
        group.MapGet("/", ListAsync);

        // Staff (RoleAccess): users who follow at least one title, for the calendar's "whose titles" picker.
        group.MapGet("/users", ListUsersAsync);
        group.MapPost("/bulk", BulkAsync);

        // The caller stops following every finished series (FinishedSeries); other users keep theirs.
        group.MapPost("/series/unfollow-finished", UnfollowFinishedSeriesAsync);
        group.MapGet("/{mediaType}/{id:int}", GetAsync);
        group.MapPut("/{mediaType}/{id:int}", UpdateAsync);
        group.MapDelete("/{mediaType}/{id:int}", DeleteAsync);

        return app;
    }

    private static async Task<IResult> ListAsync(HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId) return Results.Ok(Array.Empty<SubscriptionDto>());
        var rows = await db.MediaSubscriptions.AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.Id)
            .Select(s => s.MovieId != null
                ? new SubscriptionDto(MediaType.Movie, s.MovieId.Value, s.Movie!.Title, s.Movie.Year, s.Movie.PosterUrl, s.CreatedAt)
                : new SubscriptionDto(MediaType.Series, s.SeriesId!.Value, s.Series!.Title, s.Series.Year, s.Series.PosterUrl, s.CreatedAt))
            .ToListAsync(ct);
        return Results.Ok(rows);
    }

    private static async Task<IResult> ListUsersAsync(KrakarrDbContext db, CancellationToken ct) =>
        Results.Ok(await db.Users.AsNoTracking()
            .Where(u => db.MediaSubscriptions.Any(s => s.UserId == u.Id))
            .OrderBy(u => u.Username)
            .Select(u => new SubscriberDto(u.Id, u.Username, db.MediaSubscriptions.Count(s => s.UserId == u.Id)))
            .ToListAsync(ct));

    private static Task<int> UnfollowAsync(KrakarrDbContext db, int userId, bool movies, IReadOnlyCollection<int> ids, CancellationToken ct) =>
        movies
            ? db.MediaSubscriptions.Where(s => s.UserId == userId && s.MovieId != null && ids.Contains(s.MovieId.Value)).ExecuteDeleteAsync(ct)
            : db.MediaSubscriptions.Where(s => s.UserId == userId && s.SeriesId != null && ids.Contains(s.SeriesId.Value)).ExecuteDeleteAsync(ct);

    private static Task<List<int>> ExistingTitlesAsync(KrakarrDbContext db, bool movies, IReadOnlyCollection<int> ids, CancellationToken ct) =>
        movies
            ? db.Movies.AsNoTracking().Where(m => ids.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct)
            : db.Series.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);

    private static async Task<IResult> BulkAsync(BulkSubscriptionRequest req, HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId)
            return Results.Problem("Subscriptions belong to user accounts, not the API key.", statusCode: StatusCodes.Status400BadRequest);
        if (!Enum.IsDefined(req.MediaType)) return Results.NotFound();
        if (BulkLimits.Clean(req.Ids) is not { } ids) return Results.Problem(BulkLimits.InvalidMessage, statusCode: StatusCodes.Status400BadRequest);
        var movies = req.MediaType == MediaType.Movie;

        if (!req.Subscribed) return Results.Ok(new BulkResult(await UnfollowAsync(db, userId, movies, ids, ct), []));

        var titles = await ExistingTitlesAsync(db, movies, ids, ct);
        // Bounded by MaxPerUser.
        var followed = await MediaSubscriptions.Of(db, userId, req.MediaType).AsNoTracking()
            .Select(s => movies ? s.MovieId!.Value : s.SeriesId!.Value).ToListAsync(ct);
        var toAdd = titles.Except(followed).ToList();
        if (toAdd.Count == 0) return Results.Ok(new BulkResult(0, []));

        var total = await db.MediaSubscriptions.CountAsync(s => s.UserId == userId, ct);
        if (total + toAdd.Count > MediaSubscriptions.MaxPerUser)
        {
            return Results.Problem($"You can follow at most {MediaSubscriptions.MaxPerUser} titles.", statusCode: StatusCodes.Status409Conflict);
        }

        db.MediaSubscriptions.AddRange(toAdd.Select(id => new MediaSubscription
        {
            UserId = userId,
            MovieId = movies ? id : null,
            SeriesId = movies ? null : id,
        }));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A concurrent follow won the unique index for one of them.
            return Results.Problem("Your followed titles changed meanwhile; try again.", statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new BulkResult(toAdd.Count, []));
    }

    private static async Task<IResult> UnfollowFinishedSeriesAsync(HttpContext http, KrakarrDbContext db, TimeProvider time, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId)
            return Results.Problem("Subscriptions belong to user accounts, not the API key.", statusCode: StatusCodes.Status400BadRequest);
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var finished = db.Series.Where(FinishedSeries.Predicate(today)).Select(s => s.Id);
        var removed = await db.MediaSubscriptions
            .Where(sub => sub.UserId == userId && sub.SeriesId != null && finished.Contains(sub.SeriesId.Value))
            .ExecuteDeleteAsync(ct);
        return Results.Ok(new BulkResult(removed, []));
    }

    private static async Task<IResult> GetAsync(MediaType mediaType, int id, HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        if (!Enum.IsDefined(mediaType)) return Results.NotFound();
        var userId = http.User.GetUserId();
        var subscribers = MediaSubscriptions.For(db, mediaType, id).AsNoTracking();
        var subscribed = userId is not null && await subscribers.AnyAsync(s => s.UserId == userId, ct);
        IReadOnlyList<string>? names = IsStaff(http)
            ? await subscribers.OrderBy(s => s.User!.Username).Select(s => s.User!.Username).ToListAsync(ct)
            : null;
        return Results.Ok(new SubscriptionState(subscribed, names));
    }

    private static async Task<IResult> UpdateAsync(MediaType mediaType, int id, HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId)
            return Results.Problem("Subscriptions belong to user accounts, not the API key.", statusCode: StatusCodes.Status400BadRequest);
        if (!Enum.IsDefined(mediaType)) return Results.NotFound();
        var exists = mediaType == MediaType.Movie
            ? await db.Movies.AnyAsync(m => m.Id == id, ct)
            : await db.Series.AnyAsync(s => s.Id == id, ct);
        if (!exists) return Results.NotFound();

        if (!await MediaSubscriptions.For(db, mediaType, id).AnyAsync(s => s.UserId == userId, ct)
            && await db.MediaSubscriptions.CountAsync(s => s.UserId == userId, ct) >= MediaSubscriptions.MaxPerUser)
        {
            return Results.Problem($"You can follow at most {MediaSubscriptions.MaxPerUser} titles.", statusCode: StatusCodes.Status409Conflict);
        }

        try
        {
            await MediaSubscriptions.SubscribeAsync(db, [userId], mediaType, id, ct);
        }
        catch (DbUpdateException)
        {
            // A concurrent subscribe won the unique index: already subscribed.
        }

        return Results.NoContent();
    }

    private static async Task<IResult> DeleteAsync(MediaType mediaType, int id, HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId || !Enum.IsDefined(mediaType)) return Results.NoContent();
        await MediaSubscriptions.For(db, mediaType, id).Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);
        return Results.NoContent();
    }

    private static bool IsStaff(HttpContext http) => http.User.GetRole() is UserRole.Admin or UserRole.Manager;
}
