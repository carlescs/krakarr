using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Jobs;
using Krakarr.Core.Metadata;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Ratings;

/// <summary>
/// Keeps the scores and facts stored on library movies and series current, so the library can be sorted and filtered
/// by them. Runs hourly and spends at most a 24th of <see cref="MetadataSettings.RatingsDailyLimit"/> per run: titles never
/// looked up first (newly added ones), then the ones looked up longest ago.
/// </summary>
public sealed class RatingsRefreshTask(KrakarrDbContext db, ISettingsService settings, RatingsService ratings, TimeProvider time, ILogger<RatingsRefreshTask> logger) : IScheduledTask
{
    /// <summary>Scores move slowly; a title is looked up again at most this often.</summary>
    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(7);

    /// <summary>Failed lookups in a row after which a run gives up (the service is down); one odd title doesn't stop the others.</summary>
    private const int MaxFailures = 3;

    public string Name => "Refresh ratings";
    public TimeSpan Interval => TimeSpan.FromHours(1);
    public TimeSpan InitialDelay => TimeSpan.FromMinutes(3);

    public async ValueTask<TimeSpan?> GetIntervalAsync(CancellationToken cancellationToken)
    {
        var meta = await settings.GetAsync<MetadataSettings>(cancellationToken);
        return meta.RatingsProvider.Length == 0 || meta.RatingsDailyLimit <= 0 ? null : Interval;
    }

    private sealed record Due(int Id, bool IsMovie, string ImdbId, DateTimeOffset? Updated);

    /// <summary>Requests one run may make.</summary>
    public static int Budget(int dailyLimit) => dailyLimit <= 0 ? 0 : Math.Max(1, (int)Math.Ceiling(dailyLimit / 24.0));

    /// <summary>The titles whose ratings are oldest (never looked up first), at most <paramref name="budget"/>.</summary>
    private async Task<List<Due>> DueAsync(int budget, CancellationToken ct)
    {
        var staleBefore = time.GetUtcNow() - RefreshAfter;
        var movies = await db.Movies.AsNoTracking()
            .Where(m => m.ImdbId != null && (m.OmdbUpdated == null || m.OmdbUpdated < staleBefore))
            .OrderBy(m => m.OmdbUpdated == null ? 0 : 1).ThenBy(m => m.OmdbUpdated).ThenBy(m => m.Id)
            .Select(m => new Due(m.Id, true, m.ImdbId!, m.OmdbUpdated))
            .Take(budget)
            .ToListAsync(ct);
        var series = await db.Series.AsNoTracking()
            .Where(s => s.ImdbId != null && (s.OmdbUpdated == null || s.OmdbUpdated < staleBefore))
            .OrderBy(s => s.OmdbUpdated == null ? 0 : 1).ThenBy(s => s.OmdbUpdated).ThenBy(s => s.Id)
            .Select(s => new Due(s.Id, false, s.ImdbId!, s.OmdbUpdated))
            .Take(budget)
            .ToListAsync(ct);
        return movies.Concat(series).OrderBy(d => d.Updated ?? DateTimeOffset.MinValue).Take(budget).ToList();
    }

    /// <summary>Saves the looked-up ratings on the title; false when it was removed or got another IMDb id meanwhile (left for the next run).</summary>
    private async Task<bool> ApplyAsync(Due item, RatingsInfo? info, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        IOmdbFields? entity = item.IsMovie
            ? await db.Movies.FirstOrDefaultAsync(m => m.Id == item.Id, ct)
            : await db.Series.FirstOrDefaultAsync(s => s.Id == item.Id, ct);
        if (entity is null || entity.ImdbId != item.ImdbId) return false;

        RatingsInfo.Apply(entity, info, time.GetUtcNow());
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var meta = await settings.GetAsync<MetadataSettings>(cancellationToken);
        // Run manually with a limit of 0, still look up a few so "Run now" does something.
        var budget = Budget(meta.RatingsDailyLimit > 0 ? meta.RatingsDailyLimit : 24);
        // Off, or its plugin isn't loaded: what is stored stays as it is.
        if (ratings.Provider(meta) is not { } provider) return;

        var due = await DueAsync(budget, cancellationToken);
        if (due.Count == 0) return;

        var updated = 0;
        var failures = 0;
        foreach (var item in due)
        {
            var lookup = await ratings.LookupAsync(provider, meta, item.ImdbId, cancellationToken);
            if (lookup?.Outcome is RatingsOutcome.Refused || (lookup is null && ++failures >= MaxFailures))
            {
                // A refused key or an unreachable service fails every remaining lookup too; the next run tries again.
                logger.LogWarning("Ratings refresh stopped after {Updated} title(s): {Provider} {Reason}", updated, provider.DisplayName, lookup is null ? "keeps failing" : "refused the key");
                break;
            }

            if (lookup is not { } found) continue;
            failures = 0;

            if (await ApplyAsync(item, found.Info, cancellationToken)) updated++;
        }

        db.ChangeTracker.Clear();
        logger.LogInformation("Ratings refresh: updated {Updated} of {Due} title(s)", updated, due.Count);
    }
}
