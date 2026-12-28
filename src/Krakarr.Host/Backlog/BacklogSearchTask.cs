using Krakarr.Core.Configuration;
using Krakarr.Core.Jobs;
using Krakarr.Data;
using Krakarr.Host.Endpoints;
using Krakarr.Indexers;
using Krakarr.Movies;
using Krakarr.Series;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Backlog;

/// <summary>
/// Searches the indexers again for what the library still wants (<see cref="WantedService"/>), which RSS sync only finds
/// when a new release shows up. Each run covers a limited batch, those searched longest ago first, so the whole backlog
/// gets its turn over time. Off unless turned on in <see cref="AutomationSettings"/>; it can always be run by hand.
/// </summary>
public sealed class BacklogSearchTask(
    KrakarrDbContext db,
    WantedService wanted,
    MovieService movies,
    SeriesService series,
    IndexerBackoff backoff,
    ISettingsService settings,
    TimeProvider time,
    ILogger<BacklogSearchTask> logger) : IScheduledTask
{
    private static readonly TimeSpan MinimumDelay = TimeSpan.FromMinutes(15);

    public string Name => "Search for missing and upgradable titles";
    public TimeSpan Interval => TimeSpan.FromHours(new AutomationSettings().BacklogSearchIntervalHours);
    public TimeSpan InitialDelay => MinimumDelay;

    /// <summary>Wait between searches, so a batch doesn't hit the indexers all at once.</summary>
    public TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The schedule lives in memory, so count the first run from the last one; otherwise every restart would search again.</summary>
    public async ValueTask<TimeSpan> GetInitialDelayAsync(CancellationToken cancellationToken)
    {
        if ((await settings.GetAsync<BacklogSearchState>(cancellationToken)).LastRun is not { } last) return MinimumDelay;
        var interval = (await settings.GetAsync<AutomationSettings>(cancellationToken)).BacklogSearchInterval ?? Interval;
        var due = last + interval - time.GetUtcNow();
        if (due < MinimumDelay) return MinimumDelay;
        return due > interval ? interval : due;
    }

    public async ValueTask<TimeSpan?> GetIntervalAsync(CancellationToken cancellationToken) =>
        (await settings.GetAsync<AutomationSettings>(cancellationToken)).BacklogSearchInterval;

    /// <summary>A wanted movie or episode. <paramref name="SeriesId"/> is null for a movie.</summary>
    private sealed record Item(int Id, int? SeriesId, int Season, DateTimeOffset? LastSearched);

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        await settings.SaveAsync(new BacklogSearchState { LastRun = time.GetUtcNow() }, cancellationToken);
        var indexers = await db.Indexers.AsNoTracking().Where(i => i.Enabled).Select(i => i.Id).ToListAsync(cancellationToken);
        if (indexers.All(backoff.IsDisabled)) return; // none to ask; don't mark anything as searched

        var automation = await settings.GetAsync<AutomationSettings>(cancellationToken);
        var batch = await BatchAsync(Math.Clamp(automation.BacklogSearchMaxItems, 1, AutomationSettings.MaxBacklogSearchMaxItems),
            automation.BacklogSearchCutoffUnmet, cancellationToken);

        // The episodes of a season go together, so several of them are searched as a season first.
        var searches = batch.GroupBy(i => (i.SeriesId, i.Season, MovieId: i.SeriesId is null ? i.Id : 0)).ToList();
        var done = 0;
        foreach (var search in searches)
        {
            if (indexers.All(backoff.IsDisabled))
            {
                logger.LogInformation("Backlog search: stopped after {Done} of {Count} search(es), every indexer is failing", done, searches.Count);
                return;
            }

            if (done++ > 0 && Pause > TimeSpan.Zero) await Task.Delay(Pause, time, cancellationToken);
            db.ChangeTracker.Clear(); // the searches save their own changes; keep only the current title tracked
            await SearchAsync(search.Key.SeriesId, search.Key.Season, search.Select(i => i.Id).ToList(), cancellationToken);
        }

        if (done > 0) logger.LogInformation("Backlog search: searched for {Count} movie(s) and episode(s)", batch.Count);
    }

    private async Task SearchAsync(int? seriesId, int season, List<int> ids, CancellationToken ct)
    {
        try
        {
            var outcome = seriesId is { } id
                ? await series.AutoSearchAsync(id, season, ids, ct, Pause)
                : await movies.AutoSearchAsync(ids[0], ct);
            logger.LogDebug("Backlog search: {Outcome}", outcome);
        }
        catch (KeyNotFoundException)
        {
            // Deleted since the batch was picked.
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Backlog search failed for {Kind} {Ids}", seriesId is null ? "movie" : "episodes", string.Join(", ", ids));
            // Still counts as its turn, or a title that always fails would hold up the others.
            DateTimeOffset? now = time.GetUtcNow();
            if (seriesId is null) await db.Movies.Where(m => ids.Contains(m.Id)).ExecuteUpdateAsync(s => s.SetProperty(m => m.LastSearched, now), ct);
            else await db.Episodes.Where(e => ids.Contains(e.Id)).ExecuteUpdateAsync(s => s.SetProperty(e => e.LastSearched, now), ct);
        }
    }

    /// <summary>
    /// Up to <paramref name="max"/> items: missing ones first, then files below the cutoff. A quarter of the batch is kept
    /// for the latter, or titles that can't be found anywhere would keep upgrades from ever getting their turn.
    /// </summary>
    private async Task<List<Item>> BatchAsync(int max, bool includeCutoff, CancellationToken ct)
    {
        var busy = (await series.ActiveEpisodeIdsAsync(ct)).ToList();
        var missing = await OldestAsync(wanted.MissingMovies(), wanted.MissingEpisodes(), busy, max, ct);
        if (!includeCutoff) return missing;

        var cutoff = await OldestAsync(await wanted.CutoffMoviesAsync(ct), await wanted.CutoffEpisodesAsync(ct), busy, max, ct);
        var reserved = Math.Min(cutoff.Count, max / 4);
        var first = missing.Take(max - reserved).ToList();
        return [.. first, .. cutoff.Take(max - first.Count)];
    }

    /// <summary>The movies and episodes searched longest ago (never searched first), without those already downloading.</summary>
    private async Task<List<Item>> OldestAsync(IQueryable<Core.Domain.Movie> movieQuery, IQueryable<WantedEpisode> episodeQuery, List<int> busy, int max, CancellationToken ct)
    {
        // SQLite and PostgreSQL disagree on where nulls sort, hence the first key.
        var movieItems = await movieQuery
            .Where(m => !db.Downloads.Any(d => d.MovieId == m.Id && !d.Imported && d.ImportMessage == null))
            .OrderBy(m => m.LastSearched != null).ThenBy(m => m.LastSearched).ThenBy(m => m.Id)
            .Take(max)
            .Select(m => new Item(m.Id, null, 0, m.LastSearched))
            .ToListAsync(ct);
        var episodeItems = await episodeQuery
            .Where(x => !busy.Contains(x.Episode.Id))
            .OrderBy(x => x.Episode.LastSearched != null).ThenBy(x => x.Episode.LastSearched)
            .ThenBy(x => x.Episode.SeriesId).ThenBy(x => x.Episode.SeasonNumber).ThenBy(x => x.Episode.EpisodeNumber)
            .Take(max)
            .Select(x => new Item(x.Episode.Id, x.Episode.SeriesId, x.Episode.SeasonNumber, x.Episode.LastSearched))
            .ToListAsync(ct);

        // On equal dates (never searched, above all) movies and episodes take turns.
        return movieItems.Index().Concat(episodeItems.Index())
            .OrderBy(x => x.Item.LastSearched ?? DateTimeOffset.MinValue).ThenBy(x => x.Index)
            .Select(x => x.Item)
            .Take(max)
            .ToList();
    }
}
