using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Jobs;
using Krakarr.Core.Metadata;
using Krakarr.Data;
using Krakarr.Indexers;
using Krakarr.Media.CustomFormats;
using Krakarr.Media.Parsing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Series;

/// <summary>Periodically pulls the latest TV releases and grabs wanted episodes of monitored series.</summary>
public sealed class SeriesRssSyncTask(
    KrakarrDbContext db,
    IIndexerSearchService indexerSearch,
    SeriesService seriesService,
    ISettingsService settings,
    TimeProvider time,
    ILogger<SeriesRssSyncTask> logger) : IScheduledTask
{
    public string Name => "RSS sync (series)";
    public TimeSpan Interval => TimeSpan.FromMinutes(new AutomationSettings().RssSyncIntervalMinutes);
    public TimeSpan InitialDelay => TimeSpan.FromMinutes(2);

    public async ValueTask<TimeSpan?> GetIntervalAsync(CancellationToken cancellationToken) =>
        (await settings.GetAsync<AutomationSettings>(cancellationToken)).RssSyncInterval;

    private sealed record MonitoredSeries(int Id, string Title, string MetadataTitle, int? TvdbId, int? TmdbId, int LibraryId, EpisodeNumbering Numbering);

    private sealed record SyncContext(DateOnly Today, LanguageSettings Languages, HashSet<int> Busy, CustomFormatSet Formats, RevisionRules Revisions);

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        // Only the fields needed to match releases; a series (with the episodes of the seasons the feed names) is loaded only when it has candidates.
        var monitored = await db.Series.AsNoTracking().Where(s => s.Monitored)
            .Select(s => new MonitoredSeries(s.Id, s.Title, s.MetadataTitle, s.TvdbId, s.TmdbId, s.LibraryId,
                s.Numbering == EpisodeNumbering.Library ? s.Library!.DefaultNumbering : s.Numbering))
            .ToListAsync(cancellationToken);
        if (monitored.Count == 0) return;

        // The feed also covers the extra categories of the libraries with monitored series.
        var libraryIds = monitored.Select(s => s.LibraryId).Distinct().ToList();
        var extraCategories = (await db.Libraries.AsNoTracking().Where(l => libraryIds.Contains(l.Id)).Select(l => l.SearchCategories).ToListAsync(cancellationToken))
            .SelectMany(c => c).Distinct().ToList();
        var numberings = monitored.Select(s => s.Numbering).Distinct().ToList();
        var feed = await indexerSearch.SearchAsync(new SearchCriteria { Type = SearchType.Tv, Rss = true, ExtraCategories = extraCategories }, ct: cancellationToken);
        logger.LogInformation("RSS sync (series): {Count} release(s) from indexers", feed.Releases.Count);

        // Group releases by the series they name, so each series is only loaded when it has candidates.
        var byTitle = feed.Releases
            .Select(r => (Release: r, Parsed: ReleaseParser.Parse(r.Title)))
            .Where(x => x.Parsed.SeasonNumber is not null || numberings.Exists(n => EpisodeDecisionEngine.NamesEpisodes(x.Parsed, n)))
            .GroupBy(x => ReleaseParser.NormalizeTitle(x.Parsed.Title))
            .ToDictionary(g => g.Key, g => g.Select(x => x.Release).ToList());
        var alternates = await AlternateTitleMatchesAsync(db, byTitle.Keys, cancellationToken);

        var context = new SyncContext(
            DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime),
            await settings.GetAsync<LanguageSettings>(cancellationToken),
            await seriesService.ActiveEpisodeIdsAsync(cancellationToken),
            await seriesService.FormatsAsync(cancellationToken),
            RevisionRules.For(await settings.GetAsync<AutomationSettings>(cancellationToken), time.GetUtcNow(), automatic: true));
        foreach (var info in monitored)
        {
            var candidates = Candidates(info, byTitle, alternates, feed.Releases);
            if (candidates.Count > 0) await SyncSeriesAsync(info, candidates, context, cancellationToken);
        }
    }

    /// <summary>The feed's releases that name the series (by title or alternate title) or carry its ids.</summary>
    private static List<ReleaseInfo> Candidates(MonitoredSeries info, Dictionary<string, List<ReleaseInfo>> byTitle, ILookup<int, string> alternates,
        IReadOnlyList<ReleaseInfo> releases) =>
        new[] { SeriesNaming.NormalizedTitle(info.Title), SeriesNaming.NormalizedTitle(info.MetadataTitle) }
            .Concat(alternates[info.Id])
            .Where(t => t.Length > 0)
            .Distinct()
            .SelectMany(t => byTitle.GetValueOrDefault(t) ?? [])
            .Concat(releases.Where(r => (info.TvdbId is not null && r.TvdbId == info.TvdbId) || (info.TmdbId is not null && r.TmdbId == info.TmdbId)))
            .Distinct()
            .ToList();

    private async Task SyncSeriesAsync(MonitoredSeries info, List<ReleaseInfo> candidates, SyncContext context, CancellationToken ct)
    {
        // Every operation below saves its own changes, so drop the previous series from the change tracker
        // instead of accumulating the whole library in this scope's DbContext.
        db.ChangeTracker.Clear();
        // Only the episodes the candidates can map to: releases name one (scene) season each.
        var parsedCandidates = candidates.Select(r => ReleaseParser.Parse(r.Title)).ToList();
        var seasons = parsedCandidates.Select(p => p.SeasonNumber).OfType<int>().Distinct().ToList();
        // Anime releases without a season name absolute episode numbers instead.
        var absolute = info.Numbering == EpisodeNumbering.Absolute
            ? parsedCandidates.Where(p => p.IsAbsolute).SelectMany(p => p.AbsoluteEpisodeNumbers).Distinct().ToList() : [];
        // And those of daily shows their air date.
        var dates = info.Numbering == EpisodeNumbering.Daily ? parsedCandidates.Where(p => p.IsDaily).Select(p => p.AirDate).OfType<DateOnly>().Distinct().ToList() : [];
        if (seasons.Count == 0 && absolute.Count == 0 && dates.Count == 0) return;
        var series = await seriesService.LoadForSeasonsAsync(info.Id, seasons, ct, absolute, dates);
        if (series?.QualityProfile is null) return;

        var blocklist = await Downloads.FailedDownloads.ForSeriesAsync(db, series.Id, ct);
        var decisions = EpisodeDecisionEngine.Evaluate(series, series.QualityProfile, candidates, null, requireMonitored: true, context.Today,
            new(context.Languages.For(series.Languages), context.Formats, blocklist, context.Revisions));
        foreach (var decision in EpisodeDecisionEngine.SelectGrabs(decisions, context.Busy))
        {
            try
            {
                await seriesService.GrabAsync(series, decision.Release, decision.Episodes, ct);
                foreach (var e in decision.Episodes) context.Busy.Add(e.Id);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or HttpRequestException)
            {
                logger.LogWarning("Could not grab {Release}: {Message}", decision.Release.Title, ex.Message);
            }
        }
    }

    /// <summary>Series ids whose alternate titles equal one of the normalised release titles (a slim lookup, not the library).</summary>
    internal static async Task<ILookup<int, string>> AlternateTitleMatchesAsync(KrakarrDbContext db, IEnumerable<string> normalizedTitles, CancellationToken ct)
    {
        var titles = normalizedTitles.Where(t => t.Length > 0).ToList();
        if (titles.Count == 0) return Array.Empty<int>().ToLookup(x => x, _ => string.Empty);
        var rows = await db.AlternateTitles.AsNoTracking()
            .Where(t => t.SeriesId != null && titles.Contains(t.NormalizedTitle))
            .Select(t => new { SeriesId = t.SeriesId!.Value, t.NormalizedTitle })
            .ToListAsync(cancellationToken: ct);
        return rows.ToLookup(r => r.SeriesId, r => r.NormalizedTitle);
    }
}

/// <summary>Refreshes series metadata and episode lists from the configured source (TMDB or TheTVDB) and rescans series folders twice a day.</summary>
public sealed class SeriesRefreshTask(KrakarrDbContext db, SeriesService seriesService, ILogger<SeriesRefreshTask> logger) : IScheduledTask
{
    public string Name => "Refresh series metadata";
    public TimeSpan Interval => TimeSpan.FromHours(12);
    public TimeSpan InitialDelay => TimeSpan.FromMinutes(5);

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        foreach (var id in await db.Series.AsNoTracking().Select(s => s.Id).ToListAsync(cancellationToken))
        {
            db.ChangeTracker.Clear(); // RefreshAsync saves; don't keep every refreshed series (and its episodes) tracked
            var series = await seriesService.LoadAsync(id, cancellationToken);
            if (series is null) continue;
            if (failures >= 3)
            {
                await seriesService.RescanDiskAsync(series, cancellationToken);
                continue;
            }

            try
            {
                await seriesService.RefreshAsync(series, cancellationToken);
                failures = 0;
            }
            catch (MetadataException ex)
            {
                logger.LogWarning("Could not refresh {Title}: {Message}", series.Title, ex.Message);
                failures++; // likely a missing key or the source is down; don't spam metadata source, still rescan disk
            }
        }
    }
}
