using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Notifications;
using Krakarr.Data;
using Krakarr.Host.Auth;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Endpoints;

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notifications").WithTags("Notifications");

        // Everything the caller should look at, from every registered source, most severe and most recent first.
        group.MapGet("/", async (HttpContext http, KrakarrDbContext db, IEnumerable<INotificationSource> sources, CancellationToken ct) =>
        {
            var context = new NotificationContext(http.User.GetUserId(), http.User.GetRole());
            var all = await ActiveAsync(sources, context, ct);
            if (all.Count > 0 && context.UserId is { } userId)
            {
                var dismissed = await db.NotificationDismissals.AsNoTracking()
                    .Where(d => d.UserId == userId)
                    .ToDictionaryAsync(d => d.NotificationId, ct);
                all.RemoveAll(n => dismissed.TryGetValue(n.Id, out var d) && IsDismissed(n, d));
            }

            return Results.Ok(all
                .OrderByDescending(n => n.Severity).ThenByDescending(n => n.Date ?? DateTimeOffset.MinValue).ToList());
        });

        group.MapDelete("/", (HttpContext http, KrakarrDbContext db, IEnumerable<INotificationSource> sources, IEventHub events, CancellationToken ct) =>
            DismissAsync(http, db, sources, events, null, ct));

        group.MapDelete("/{id}", (string id, HttpContext http, KrakarrDbContext db, IEnumerable<INotificationSource> sources, IEventHub events, CancellationToken ct) =>
            DismissAsync(http, db, sources, events, id, ct));

        return app;
    }

    /// <summary>
    /// True when <paramref name="n"/> has no activity newer than what the user dismissed. Dates are compared to the
    /// millisecond: the database truncates the stored dismissal (SQLite keeps 0.1 ms, Postgres 1 µs), while sources
    /// such as health checks date notifications from the clock at full precision.
    /// </summary>
    public static bool IsDismissed(Notification n, NotificationDismissal d)
    {
        if (n.Date is not { } date) return d.DismissedAt is null && n.Count <= d.Count;
        if (d.DismissedAt is not { } dismissedAt) return false;
        var (shown, dismissed) = (ToMilliseconds(date), ToMilliseconds(dismissedAt));
        return shown < dismissed || (shown == dismissed && (n.Count <= d.Count || !n.CountRenotifies));
    }

    private static DateTimeOffset ToMilliseconds(DateTimeOffset d) => d.AddTicks(-(d.Ticks % TimeSpan.TicksPerMillisecond));

    private static async Task<List<Notification>> ActiveAsync(IEnumerable<INotificationSource> sources, NotificationContext context, CancellationToken ct)
    {
        var all = new List<Notification>();
        foreach (var source in sources)
        {
            all.AddRange(await source.GetAsync(context, ct));
        }

        all.RemoveAll(n => n.Count <= 0);
        return all;
    }

    private static async Task<IResult> DismissAsync(HttpContext http, KrakarrDbContext db, IEnumerable<INotificationSource> sources,
        IEventHub events, string? id, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId) return Results.NoContent();
        var changed = 0;

        // Result notifications come from MediaRequest.ResultUnseen; clearing that flag dismisses the handled requests
        // themselves so a later approval or decline reports only the new ones.
        if (id is null or "requests.approved")
        {
            changed += await db.MediaRequests
                .Where(r => r.RequestedById == userId && r.ResultUnseen && r.Status == RequestStatus.Approved)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResultUnseen, false), ct);
        }

        if (id is null or "requests.declined")
        {
            changed += await db.MediaRequests
                .Where(r => r.RequestedById == userId && r.ResultUnseen && r.Status == RequestStatus.Declined)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResultUnseen, false), ct);
        }

        var context = new NotificationContext(userId, http.User.GetRole());
        var target = (await ActiveAsync(sources, context, ct))
            .Where(n => id is null || n.Id == id)
            .ToList();
        changed += await RecordDismissalsAsync(db, userId, target, ct);
        if (changed > 0) await events.PublishAsync(EventNames.NotificationsUpdated, null, ct);
        return Results.NoContent();
    }

    /// <summary>Remembers what each notification showed when the user dismissed it. Returns how many were dismissed.</summary>
    private static async Task<int> RecordDismissalsAsync(KrakarrDbContext db, int userId, List<Notification> target, CancellationToken ct)
    {
        if (target.Count == 0) return 0;

        var existing = await db.NotificationDismissals
            .Where(d => d.UserId == userId)
            .ToDictionaryAsync(d => d.NotificationId, ct);
        foreach (var n in target)
        {
            if (existing.TryGetValue(n.Id, out var row))
            {
                row.Count = n.Count;
                row.DismissedAt = n.Date;
            }
            else
            {
                db.NotificationDismissals.Add(new NotificationDismissal
                {
                    UserId = userId,
                    NotificationId = n.Id,
                    Count = n.Count,
                    DismissedAt = n.Date,
                });
            }
        }

        await db.SaveChangesAsync(ct);
        return target.Count;
    }
}

/// <summary>
/// Staff: requests waiting for approval. Users: their own requests that are still pending. Everyone: their own
/// requests that were approved or declined since they last opened the Requests page.
/// </summary>
public sealed class RequestNotificationSource(KrakarrDbContext db) : INotificationSource
{
    /// <summary>Titles named in a result notification's message; the rest are summed up as "and N more".</summary>
    internal const int NamedTitles = 3;

    public async Task<IReadOnlyList<Notification>> GetAsync(NotificationContext context, CancellationToken ct = default)
    {
        var result = new List<Notification>(3);
        if (await PendingAsync(context, ct) is { } pending) result.Add(pending);
        if (context.UserId is { } userId)
        {
            if (await ResultAsync(userId, RequestStatus.Approved, ct) is { } approved) result.Add(approved);
            if (await ResultAsync(userId, RequestStatus.Declined, ct) is { } declined) result.Add(declined);
        }

        return result;
    }

    private async Task<Notification?> PendingAsync(NotificationContext context, CancellationToken ct)
    {
        var pending = db.MediaRequests.AsNoTracking().Where(r => r.Status == RequestStatus.Pending);
        if (!context.IsStaff)
        {
            if (context.UserId is not { } userId) return null;
            pending = pending.Where(r => r.RequestedById == userId);
        }

        var summary = await pending.GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Latest = g.Max(r => r.RequestedAt) })
            .SingleOrDefaultAsync(ct);
        if (summary is null) return null;

        var n = summary.Count;
        if (context.IsStaff)
        {
            var staffTitle = n == 1 ? "1 request waiting for approval" : $"{n} requests waiting for approval";
            return new Notification("requests.pending", "request", staffTitle,
                "Approve or decline them on the Requests page.", "/requests", n, Date: summary.Latest);
        }

        var title = n == 1 ? "1 of your requests is pending" : $"{n} of your requests are pending";
        return new Notification("requests.mine", "request", title,
            "An admin or manager will review them.", "/requests", n, Date: summary.Latest);
    }

    /// <summary>The caller's requests that ended up <paramref name="status"/> and that they haven't seen yet.</summary>
    private async Task<Notification?> ResultAsync(int userId, RequestStatus status, CancellationToken ct)
    {
        var unseen = db.MediaRequests.AsNoTracking().Where(r => r.RequestedById == userId && r.ResultUnseen && r.Status == status);
        var count = await unseen.CountAsync(ct);
        if (count == 0) return null;

        var latest = await unseen.OrderByDescending(r => r.ProcessedAt).ThenByDescending(r => r.Id)
            .Select(r => new { r.Title, r.Kind, r.SeasonNumber, r.EpisodeNumber, QualityProfileName = r.QualityProfile != null ? r.QualityProfile.Name : r.QualityProfileName, r.ProcessedAt })
            .Take(NamedTitles).ToListAsync(ct);
        var titles = string.Join(", ", latest.Select(r => RequestPush.ScopeLabel(r.Kind, r.SeasonNumber, r.EpisodeNumber, r.QualityProfileName) is { } scope
            ? $"{r.Title} ({scope})"
            : r.Title));
        var message = count > latest.Count ? $"{titles} and {count - latest.Count} more" : titles;

        var approved = status == RequestStatus.Approved;
        var verb = approved ? "approved" : "declined";
        var title = count == 1 ? $"Your request was {verb}" : $"{count} of your requests were {verb}";
        return new Notification($"requests.{verb}", "request", title, message, "/requests", count, Date: latest[0].ProcessedAt);
    }
}
