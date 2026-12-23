using System.Globalization;
using System.Security.Claims;
using Krakarr.Core.Domain;
using Krakarr.Core.Push;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Data;

public static class MediaRequestUpdates
{
    /// <summary>
    /// Marks pending requests for a title approved once it is in the library, however it got there (approving the
    /// request, adding it directly or a library import), subscribes their requesters to library title
    /// <paramref name="libraryId"/> and flags the result for their notification bell. Returns how many requests changed.
    /// </summary>
    /// <param name="push">Tells each requester on their phone, when given.</param>
    public static async Task<int> ApproveMatchingAsync(KrakarrDbContext db, MediaType type, int? tmdbId, int? tvdbId, int libraryId,
        CancellationToken ct = default, IPushNotifier? push = null)
    {
        if (tmdbId is null && tvdbId is null) return 0;
        var matching = db.MediaRequests
            .Where(r => r.Kind == RequestKind.Add && r.Status == RequestStatus.Pending && r.MediaType == type
                && ((tmdbId != null && r.TmdbId == tmdbId) || (tvdbId != null && r.TvdbId == tvdbId)));

        // A title has a request or two at most (one pending request per title, plus duplicates by TheTVDB id).
        var handled = await matching.Select(r => new { r.RequestedById, r.Title, r.Year }).ToListAsync(ct);
        if (handled.Count == 0) return 0;
        await MediaSubscriptions.SubscribeAsync(db, handled.Select(r => r.RequestedById).Distinct().ToList(), type, libraryId, ct);

        var now = DateTimeOffset.UtcNow;
        var changed = await matching.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, RequestStatus.Approved).SetProperty(r => r.ProcessedAt, now)
            .SetProperty(r => r.ResultUnseen, true), ct);
        foreach (var r in handled) push?.Send(RequestPush.Result(r.RequestedById, new RequestSubject(r.Title, r.Year, type), approved: true, libraryId));
        return changed;
    }
}

/// <summary>What a request asks for, as its push notifications name it.</summary>
public sealed record RequestSubject(string Title, int Year, MediaType Type, RequestKind Kind = RequestKind.Add,
    int? SeasonNumber = null, int? EpisodeNumber = null, string? QualityProfileName = null)
{
    public static RequestSubject Of(MediaRequest request) => new(request.Title, request.Year, request.MediaType, request.Kind,
        request.SeasonNumber, request.EpisodeNumber, request.QualityProfile?.Name ?? request.QualityProfileName);

    /// <summary>The title with its year, when known.</summary>
    public string Name => Year > 0 ? $"{Title} ({Year})" : Title;

    /// <summary>See <see cref="RequestPush.ScopeLabel"/>.</summary>
    public string? Scope => RequestPush.ScopeLabel(Kind, SeasonNumber, EpisodeNumber, QualityProfileName);
}

/// <summary>Push notifications about requests, shared by the request endpoints and <see cref="MediaRequestUpdates"/>.</summary>
public static class RequestPush
{
    /// <summary>Short scope suffix for a download or quality request, e.g. "S01E02", "Season 2", "Ultra-HD"; null for Add or whole-movie download.</summary>
    public static string? ScopeLabel(RequestKind kind, int? seasonNumber, int? episodeNumber, string? qualityProfileName) => kind switch
    {
        RequestKind.Download when seasonNumber is { } s && episodeNumber is { } e => $"S{s:D2}E{e:D2}",
        RequestKind.Download when seasonNumber is { } s => s == 0 ? "Specials" : $"Season {s}",
        RequestKind.Quality when !string.IsNullOrWhiteSpace(qualityProfileName) => qualityProfileName,
        _ => null,
    };

    private static string LibraryLink(MediaType type, int id) => type == MediaType.Movie ? $"/movies/{id}" : $"/series/{id}";

    /// <summary>Tells <paramref name="userId"/> how their request was handled; approved ones open the library title.</summary>
    public static PushMessage Result(int userId, RequestSubject subject, bool approved, int? libraryId = null, string? reason = null)
    {
        var (name, scope) = (subject.Name, subject.Scope);
        var target = scope is null ? name : $"{name} · {scope}";
        var link = approved && libraryId is { } id ? LibraryLink(subject.Type, id) : "/requests";
        if (!approved)
            return new PushMessage(PushKind.RequestResult, "Request declined", reason is null ? target : $"{target}: {reason}", link, UserId: userId);

        var body = subject.Kind switch
        {
            RequestKind.Download => $"Download approved for {target}. You'll be told when it's ready to watch.",
            RequestKind.Quality when scope is not null => $"{name} was switched to {scope}.",
            RequestKind.Quality => $"{name} quality profile was updated.",
            _ => $"{name} was added to the library. You'll be told when it's ready to watch.",
        };
        return new PushMessage(PushKind.RequestResult, "Request approved", body, link, UserId: userId);
    }

    public static PushMessage Created(string username, RequestSubject subject)
    {
        var (name, scope) = (subject.Name, subject.Scope);
        var body = subject.Kind switch
        {
            RequestKind.Download when scope is not null => $"{username} requested a download for {name} · {scope}",
            RequestKind.Download => $"{username} requested a download for {name}",
            RequestKind.Quality when scope is not null => $"{username} requested {scope} quality for {name}",
            RequestKind.Quality => $"{username} requested another quality for {name}",
            _ => $"{username} requested the {(subject.Type == MediaType.Movie ? "movie" : "series")} {name}",
        };
        return new(PushKind.RequestCreated, "New request", body, "/requests", "requests");
    }
}

public static class MediaSubscriptions
{
    /// <summary>Most titles one user may follow; keeps the "My titles" filters bounded.</summary>
    public const int MaxPerUser = 5000;

    /// <summary>Subscriptions of <paramref name="userId"/> to library titles of <paramref name="type"/>.</summary>
    public static IQueryable<MediaSubscription> Of(KrakarrDbContext db, int userId, MediaType type) =>
        type == MediaType.Movie
            ? db.MediaSubscriptions.Where(s => s.UserId == userId && s.MovieId != null)
            : db.MediaSubscriptions.Where(s => s.UserId == userId && s.SeriesId != null);

    public static IQueryable<MediaSubscription> For(KrakarrDbContext db, MediaType type, int libraryId) =>
        type == MediaType.Movie
            ? db.MediaSubscriptions.Where(s => s.MovieId == libraryId)
            : db.MediaSubscriptions.Where(s => s.SeriesId == libraryId);

    /// <summary>The signed-in user's id from their <see cref="ClaimTypes.NameIdentifier"/> claim, or null for API keys.</summary>
    public static int? GetUserId(ClaimsPrincipal user) =>
        int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), CultureInfo.InvariantCulture, out var userId) ? userId : null;

    /// <summary>
    /// Makes whoever added a title follow it. Does nothing for the API key, which is no user (the user id is the
    /// sign-in's <see cref="ClaimTypes.NameIdentifier"/> claim).
    /// </summary>
    public static Task<int> FollowAsAdderAsync(KrakarrDbContext db, ClaimsPrincipal adder, MediaType type, int libraryId, CancellationToken ct = default) =>
        GetUserId(adder) is { } userId
            ? SubscribeAsync(db, [userId], type, libraryId, ct)
            : Task.FromResult(0);

    /// <summary>Subscribes users to a library title, skipping those already subscribed. Returns how many were added.</summary>
    public static async Task<int> SubscribeAsync(KrakarrDbContext db, IReadOnlyCollection<int> userIds, MediaType type, int libraryId, CancellationToken ct = default)
    {
        if (userIds.Count == 0) return 0;
        var existing = await For(db, type, libraryId).Where(s => userIds.Contains(s.UserId)).Select(s => s.UserId).ToListAsync(ct);
        var added = 0;
        foreach (var userId in userIds.Except(existing))
        {
            db.MediaSubscriptions.Add(new MediaSubscription
            {
                UserId = userId,
                MovieId = type == MediaType.Movie ? libraryId : null,
                SeriesId = type == MediaType.Series ? libraryId : null,
            });
            added++;
        }

        if (added > 0) await db.SaveChangesAsync(ct);
        return added;
    }
}
