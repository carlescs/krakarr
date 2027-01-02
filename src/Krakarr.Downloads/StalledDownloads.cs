using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Jobs;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Downloads;

/// <summary>
/// Remembers, per torrent, when its download last made progress. Fed with the statuses the clients already hold in
/// memory, so the stall check never queries the database while nothing is stalled. Torrents that left the clients are
/// pruned on every check, so it holds at most one small entry per active download.
/// </summary>
public sealed class StallTracker
{
    private readonly Dictionary<string, (long Downloaded, DateTimeOffset Since)> _progress = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    /// <summary>A torrent that should count as failed, and why.</summary>
    public sealed record Stalled(TorrentStatus Status, string Reason);

    /// <summary>
    /// Updates the tracker with the current statuses and returns the library downloads that stalled: still looking for
    /// metadata <paramref name="metadataTimeout"/> after being added, or without any progress for <paramref name="progressTimeout"/>.
    /// Paused, queued, finished, imported and failed downloads are left alone (and their clock restarts), as are manual
    /// downloads, which are not linked to the library.
    /// </summary>
    /// <summary>Why <paramref name="s"/> counts as stalled, or null. Tracks its progress; call under the lock.</summary>
    private string? CheckOne(TorrentStatus s, DateTimeOffset now, TimeSpan? metadataTimeout, TimeSpan? progressTimeout)
    {
        if (!IsWatched(s))
        {
            _progress.Remove(s.InfoHash);
            return null;
        }

        if (s.State == DownloadState.FetchingMetadata)
        {
            return metadataTimeout is { } meta && now - s.Added >= meta ? $"Download failed: no metadata after {Describe(meta)}" : null;
        }

        if (!_progress.TryGetValue(s.InfoHash, out var last) || s.Downloaded != last.Downloaded)
        {
            _progress[s.InfoHash] = (s.Downloaded, now);
            return null;
        }

        if (progressTimeout is not { } timeout || now - last.Since < timeout) return null;
        var why = s.Seeds == 0 && s.Client != DownloadClients.Direct ? "no seeds and no progress" : "no progress";
        return $"Download failed: stalled ({why} for {Describe(timeout)})";
    }

    /// <summary>Library downloads still fetching metadata or downloading, not yet imported or failed.</summary>
    private static bool IsWatched(TorrentStatus s) =>
        (s.MovieId is not null || s.SeriesId is not null) && !s.Imported && s.ImportMessage is null
        && s.CompletedAt is null && s.State is DownloadState.FetchingMetadata or DownloadState.Downloading;

    public IReadOnlyList<Stalled> Check(IReadOnlyList<TorrentStatus> statuses, DateTimeOffset now, TimeSpan? metadataTimeout, TimeSpan? progressTimeout)
    {
        var stalled = new List<Stalled>();
        lock (_lock)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in statuses)
            {
                if (seen.Add(s.InfoHash) && CheckOne(s, now, metadataTimeout, progressTimeout) is { } reason)
                {
                    stalled.Add(new Stalled(s, reason));
                }
            }

            foreach (var gone in _progress.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                _progress.Remove(gone);
            }

            foreach (var s in stalled) _progress.Remove(s.Status.InfoHash);
        }

        return stalled;
    }

    /// <summary>Number of torrents being watched (for tests).</summary>
    public int Count
    {
        get
        {
            lock (_lock) return _progress.Count;
        }
    }

    private static string Describe(TimeSpan span) =>
        span.TotalHours >= 1 && span.TotalMinutes % 60 == 0 ? $"{span.TotalHours:0} hour(s)" : $"{span.TotalMinutes:0} minute(s)";
}

/// <summary>
/// Fails library downloads whose torrent stalls (see <see cref="AutomationSettings.StalledMetadataMinutes"/> and
/// <see cref="AutomationSettings.StalledHours"/>): they are blocklisted and, when enabled, replaced by another release.
/// Works for every client through <see cref="ITorrentEngine"/>.
/// </summary>
public sealed class StalledDownloadTask(
    KrakarrDbContext db,
    ITorrentEngine engine,
    StallTracker tracker,
    FailedDownloads failedDownloads,
    ISettingsService settings,
    TimeProvider time,
    ILogger<StalledDownloadTask> logger) : IScheduledTask
{
    public string Name => "Check for stalled downloads";
    public TimeSpan Interval => TimeSpan.FromMinutes(1);
    public TimeSpan InitialDelay => TimeSpan.FromMinutes(1);

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var automation = await settings.GetAsync<AutomationSettings>(cancellationToken);
        TimeSpan? metadata = automation.StalledMetadataMinutes > 0 ? TimeSpan.FromMinutes(automation.StalledMetadataMinutes) : null;
        TimeSpan? progress = automation.StalledHours > 0 ? TimeSpan.FromHours(automation.StalledHours) : null;
        if (metadata is null && progress is null)
        {
            tracker.Check([], time.GetUtcNow(), null, null); // forget everything
            return;
        }

        foreach (var stalled in tracker.Check(engine.GetStatuses(), time.GetUtcNow(), metadata, progress))
        {
            var hash = stalled.Status.InfoHash.ToLowerInvariant();
            var download = await db.Downloads.FirstOrDefaultAsync(d => d.InfoHash == hash, cancellationToken);
            if (download is null || download.Imported || download.ImportMessage is not null) continue;
            logger.LogInformation("{Name} stalled: {Reason}", download.Name, stalled.Reason);
            await failedDownloads.MarkFailedAsync(download, stalled.Reason, byUser: false, cancellationToken);
            db.ChangeTracker.Clear();
        }
    }
}
