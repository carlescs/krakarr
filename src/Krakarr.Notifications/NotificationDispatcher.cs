using System.Threading.Channels;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Logging;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Krakarr.Notifications;

/// <summary>
/// Turns history entries into notifications. <see cref="Added"/> only queues them; a background loop then looks up the title,
/// and sends to every agent that wants the event. The queue is bounded: when services are so slow that it fills up, the
/// oldest messages are dropped rather than holding memory.
/// </summary>
public sealed class NotificationDispatcher(
    IServiceScopeFactory scopeFactory,
    NotificationSender sender,
    TimeProvider time,
    ILogger<NotificationDispatcher> logger) : BackgroundService, IHistoryObserver
{
    /// <summary>Waits before the second and third attempt.</summary>
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];

    /// <summary>Longest a service can make the queue wait.</summary>
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly Channel<NotificationMessage> _queue = Channel.CreateBounded<NotificationMessage>(new BoundedChannelOptions(200)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });

    public void Added(HistoryEntry entry)
    {
        if (ToMessage(entry) is { } message) _queue.Writer.TryWrite(message);
    }

    /// <summary>What to tell about an entry, still without its title; null when it isn't news.</summary>
    public static NotificationMessage? ToMessage(HistoryEntry entry)
    {
        if (entry.Notice is { Silent: true } || EventOf(entry) is not { } happened) return null;
        // An import's message names paths on this machine, which are nobody else's business.
        var details = happened is NotificationEvents.Failed or NotificationEvents.SubtitleDownloaded ? entry.Message : null;
        var quality = entry.QualityId is > 0 and var id ? Qualities.FindById(id) : Qualities.Unknown;
        return new NotificationMessage(happened, null, Episodes: entry.Notice?.Episodes, Quality: quality == Qualities.Unknown ? null : quality.Name,
            Release: entry.SourceTitle, Indexer: entry.Indexer, Details: details, MovieId: entry.MovieId, SeriesId: entry.SeriesId) { Date = entry.Date };
    }

    private static NotificationEvents? EventOf(HistoryEntry entry) => entry.EventType switch
    {
        HistoryEventType.Grabbed => NotificationEvents.Grabbed,
        HistoryEventType.Imported => entry.Notice is { Upgrade: true } ? NotificationEvents.Upgraded : NotificationEvents.Imported,
        HistoryEventType.DownloadFailed => NotificationEvents.Failed,
        HistoryEventType.SubtitleDownloaded => NotificationEvents.SubtitleDownloaded,
        _ => null,
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await DeliverAsync(message, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not send the notification about {Release}", LogValue.Clean(message.Release));
            }
        }
    }

    /// <summary>Sends <paramref name="message"/> to every agent that wants it. Returns how many got it.</summary>
    public async Task<int> DeliverAsync(NotificationMessage message, CancellationToken ct)
    {
        List<NotificationAgent> agents;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            agents = await db.NotificationAgents.AsNoTracking().Where(a => a.Enabled && (a.Events & message.Event) != 0).ToListAsync(ct);
            // An agent whose plugin is unloaded or gone waits for it: nothing is queued up meanwhile.
            agents.RemoveAll(a => sender.Find(a.Type) is null);
            if (agents.Count == 0) return 0;
            message = await WithTitleAsync(db, message, ct);
        }

        // Side by side, so one that is down doesn't hold up the others.
        var delivered = await Task.WhenAll(agents.Select(a => SendAsync(a, message, ct)));
        return delivered.Count(d => d);
    }

    private static async Task<NotificationMessage> WithTitleAsync(KrakarrDbContext db, NotificationMessage message, CancellationToken ct)
    {
        var title = message switch
        {
            { MovieId: { } movieId } => await db.Movies.AsNoTracking().Where(m => m.Id == movieId)
                .Select(m => new { m.Title, m.Year, m.PosterUrl }).FirstOrDefaultAsync(ct),
            { SeriesId: { } seriesId } => await db.Series.AsNoTracking().Where(s => s.Id == seriesId)
                .Select(s => new { s.Title, s.Year, s.PosterUrl }).FirstOrDefaultAsync(ct),
            _ => null,
        };
        if (title is null) return message;
        // Services fetch the picture themselves, so only a public address helps.
        var poster = title.PosterUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true ? title.PosterUrl : null;
        return message with { Title = title.Title, Year = title.Year, PosterUrl = poster };
    }

    private async Task<bool> SendAsync(NotificationAgent agent, NotificationMessage message, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (sender.Find(agent.Type) is not { } service) return false; // unloaded between attempts
            var result = await sender.SendAsync(service, agent.Settings, message, ct);
            if (result.Delivered) return true;
            if (!result.Retry || attempt == RetryDelays.Length)
            {
                logger.LogWarning("Could not notify {Agent} about {Release}: {Problem}", LogValue.Clean(agent.Name), LogValue.Clean(message.Release),
                    LogValue.Clean(result.Problem));
                return false;
            }

            await Task.Delay(Delay(attempt, result.RetryAfter), time, ct);
        }
    }

    private static TimeSpan Delay(int attempt, TimeSpan? asked)
    {
        var delay = asked > RetryDelays[attempt] ? asked.Value : RetryDelays[attempt];
        return delay < MaxRetryDelay ? delay : MaxRetryDelay;
    }
}
