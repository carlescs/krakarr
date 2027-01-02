using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Core.Push;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Downloads;

/// <summary>What a failed download was for: the movie, or the series and episodes, to search again.</summary>
public sealed record FailedDownloadTarget(int? MovieId, int? SeriesId, IReadOnlyList<int> EpisodeIds);

/// <summary>
/// Searches again for the media of a failed download. Implemented by the movie and series modules; an implementation
/// returns null for targets that are not its own.
/// </summary>
public interface IFailedDownloadSearch
{
    Task<string?> SearchAsync(FailedDownloadTarget target, CancellationToken ct = default);
}

/// <summary>
/// Handles downloads that failed: blocklists the release so it is never grabbed again and, when
/// <see cref="AutomationSettings.RedownloadFailed"/> is on, removes the torrent (and its data) and queues a search for
/// another release.
/// </summary>
public sealed class FailedDownloads(
    KrakarrDbContext db,
    ITorrentEngine engine,
    ISettingsService settings,
    ICommandQueue commands,
    IEventHub eventHub,
    IPushNotifier push,
    ILogger<FailedDownloads> logger)
{
    /// <summary>
    /// Marks a download as failed (it stalled, or the user gave up on it): records the failure in its row and in history,
    /// then blocklists it like <see cref="BlocklistAsync"/>.
    /// </summary>
    /// <param name="byUser">The user removed it: the torrent is removed even when automatic redownload is off.</param>
    public async Task MarkFailedAsync(Download download, string reason, bool byUser, CancellationToken ct = default)
    {
        if (!download.Imported) download.ImportMessage = reason;
        var entry = new HistoryEntry
        {
            EventType = HistoryEventType.DownloadFailed,
            SourceTitle = download.Name,
            MovieId = download.MovieId,
            SeriesId = download.SeriesId,
            QualityId = download.QualityId,
            Indexer = download.IndexerName,
            Message = reason,
            Notice = new(Silent: byUser),
        };
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);
        logger.LogWarning("{Reason} ({Name})", reason, download.Name);
        await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        if (!byUser)
        {
            push.Send(new PushMessage(PushKind.ImportFailed, download.Name, reason, "/activity", $"failed-{download.Id}",
                MovieId: download.MovieId, SeriesId: download.SeriesId));
        }

        await BlocklistAsync(download, reason, byUser, ct);
    }

    /// <summary>
    /// Blocklists the release of a failed download (whose failure the caller has already recorded) and, when automatic
    /// redownload is on, removes the torrent with its data and queues a search for the movie or episodes.
    /// </summary>
    /// <param name="forceRemove">Remove the torrent even when automatic redownload is off.</param>
    public async Task BlocklistAsync(Download download, string reason, bool forceRemove = false, CancellationToken ct = default)
    {
        var hash = download.InfoHash.ToLowerInvariant();
        if (!await db.Blocklist.AnyAsync(b => b.InfoHash == hash, ct))
        {
            db.Blocklist.Add(new BlocklistEntry
            {
                MovieId = download.MovieId,
                SeriesId = download.SeriesId,
                EpisodeIds = [.. download.EpisodeIds],
                SourceTitle = download.Name,
                InfoHash = hash,
                Indexer = download.IndexerName,
                QualityId = download.QualityId,
                Reason = Truncate(reason, 1000),
            });
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Blocklisted {Name}", download.Name);
        }

        var automation = await settings.GetAsync<AutomationSettings>(ct);
        if (automation.RedownloadFailed || forceRemove)
        {
            try
            {
                await engine.RemoveAsync(download.InfoHash, deleteData: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not remove failed download {Name}", download.Name);
            }
        }

        if (automation.RedownloadFailed && (download.MovieId is not null || download.SeriesId is not null))
        {
            QueueSearch(new FailedDownloadTarget(download.MovieId, download.SeriesId, [.. download.EpisodeIds]), download.Name);
        }
    }

    /// <summary>Blocklists a release by name only (a history entry whose download is gone).</summary>
    public async Task BlocklistAsync(HistoryEntry entry, string reason, CancellationToken ct = default)
    {
        var exists = await db.Blocklist.AnyAsync(b => b.SourceTitle == entry.SourceTitle && b.Indexer == entry.Indexer
            && b.MovieId == entry.MovieId && b.SeriesId == entry.SeriesId, ct);
        if (exists) return;
        db.Blocklist.Add(new BlocklistEntry
        {
            MovieId = entry.MovieId,
            SeriesId = entry.SeriesId,
            SourceTitle = entry.SourceTitle,
            Indexer = entry.Indexer,
            QualityId = entry.QualityId,
            Reason = Truncate(reason, 1000),
        });
        await db.SaveChangesAsync(ct);
    }

    private void QueueSearch(FailedDownloadTarget target, string failedName) =>
        commands.Enqueue($"Search again after failed download: {failedName}", async (sp, ct) =>
        {
            foreach (var search in sp.GetServices<IFailedDownloadSearch>())
            {
                if (await search.SearchAsync(target, ct) is { } result) return result;
            }

            return null;
        });

    /// <summary>The blocklisted releases of a movie (plus those linked to nothing), as the movie decision engine needs them.</summary>
    public static async Task<ReleaseBlocklist> ForMovieAsync(KrakarrDbContext db, int movieId, CancellationToken ct = default) =>
        new(await db.Blocklist.AsNoTracking()
            .Where(b => b.MovieId == movieId || (b.MovieId == null && b.SeriesId == null))
            .Select(b => new BlockedRelease(b.SourceTitle, b.InfoHash, b.Indexer))
            .ToListAsync(ct));

    /// <summary>The blocklisted releases of a series (plus those linked to nothing), as the episode decision engine needs them.</summary>
    public static async Task<ReleaseBlocklist> ForSeriesAsync(KrakarrDbContext db, int seriesId, CancellationToken ct = default) =>
        new(await db.Blocklist.AsNoTracking()
            .Where(b => b.SeriesId == seriesId || (b.MovieId == null && b.SeriesId == null))
            .Select(b => new BlockedRelease(b.SourceTitle, b.InfoHash, b.Indexer))
            .ToListAsync(ct));

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
