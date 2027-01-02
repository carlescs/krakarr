using System.Runtime.CompilerServices;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Logging;
using Krakarr.Core.Metadata;
using Krakarr.Core.Telemetry;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Krakarr.Media.CustomFormats;
using Krakarr.Media.Files;
using Krakarr.Media.Parsing;
using Krakarr.Subtitles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Series;

/// <param name="ExistingPath">Use this existing folder as-is (library import) instead of building one from the naming format.</param>
/// <param name="Title">Title to use instead of the metadata one, e.g. to tell apart two series with the same name; null or blank = the metadata title.</param>
public sealed record AddSeriesRequest(
    int? TmdbId, int? TvdbId, int QualityProfileId, string RootFolderPath, MonitorMode Monitor = MonitorMode.All, bool SeasonFolder = true, bool SearchForMissing = true,
    string? ExistingPath = null, IReadOnlyList<string>? Languages = null, string? Title = null);

public sealed class SeriesService(
    KrakarrDbContext db,
    ISeriesMetadata metadata,
    ISettingsService settings,
    IIndexerSearchService indexerSearch,
    IDownloadService downloads,
    IEventHub eventHub,
    TimeProvider time,
    SceneMappingDirectory sceneMappings,
    ILogger<SeriesService> logger,
    Krakarr.Core.Push.IPushNotifier? push = null,
    CustomFormatCache? formatCache = null)
{
    private DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    /// <summary>The library's compiled custom formats (cached until they are edited).</summary>
    public Task<CustomFormatSet> FormatsAsync(CancellationToken ct = default) =>
        formatCache?.GetAsync(db.CustomFormats, ct) ?? Task.FromResult(CustomFormatSet.Empty);

    /// <summary>Loads a series with everything the decision engine and import need.</summary>
    public Task<Core.Domain.Series?> LoadAsync(int id, CancellationToken ct = default) =>
        db.Series
            .Include(s => s.QualityProfile)
            .Include(s => s.Library)
            .Include(s => s.Seasons)
            .Include(s => s.Episodes).ThenInclude(e => e.EpisodeFile)
            .Include(s => s.AlternateTitles)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == id, ct);

    /// <summary>
    /// A series with only the episodes releases for the given (scene) seasons can map to, for matching RSS releases
    /// without loading every episode of long-running shows. Episodes are matched on their season or their scene season,
    /// which covers everything <see cref="SceneNumbering"/> can return for those seasons.
    /// </summary>
    /// <param name="absoluteNumbers">Also loads the episodes with these absolute numbers (anime releases without a season).</param>
    /// <param name="airDates">Also loads the episodes that aired on these dates (releases of daily shows).</param>
    public Task<Core.Domain.Series?> LoadForSeasonsAsync(int id, IReadOnlyCollection<int> seasons, CancellationToken ct = default,
        IReadOnlyCollection<int>? absoluteNumbers = null, IReadOnlyCollection<DateOnly>? airDates = null)
    {
        IReadOnlyCollection<int> absolute = absoluteNumbers ?? [];
        IReadOnlyCollection<DateOnly> dates = airDates ?? [];
        return db.Series
            .Include(s => s.QualityProfile)
            .Include(s => s.Library)
            .Include(s => s.Episodes.Where(e => seasons.Contains(e.SeasonNumber)
                || (e.SceneSeasonNumber != null && seasons.Contains(e.SceneSeasonNumber.Value))
                || (e.AbsoluteNumber != null && absolute.Contains(e.AbsoluteNumber.Value))
                || (e.AirDate != null && dates.Contains(e.AirDate.Value))))
            .ThenInclude(e => e.EpisodeFile)
            .Include(s => s.AlternateTitles)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == id, ct);
    }

    // ---- Library -----------------------------------------------------------------------------

    public async Task<Core.Domain.Series> AddAsync(AddSeriesRequest request, CancellationToken ct = default)
    {
        var ids = new SeriesIds(request.TmdbId, request.TvdbId);
        if (ids.IsEmpty)
            throw new InvalidOperationException("A TMDB or TheTVDB id is required");
        if (await InLibraryAsync(ids, null, ct))
            throw new InvalidOperationException("Series is already in the library");
        if (!await db.QualityProfiles.AnyAsync(p => p.Id == request.QualityProfileId, ct))
            throw new InvalidOperationException("Quality profile does not exist");
        if (string.IsNullOrWhiteSpace(request.RootFolderPath) && string.IsNullOrWhiteSpace(request.ExistingPath))
            throw new InvalidOperationException("A root folder is required");
        if (request.Title?.Trim().Length > MaxTitleLength)
            throw new InvalidOperationException($"Title must be at most {MaxTitleLength} characters");

        var info = await metadata.GetSeriesAsync(ids, ct);
        if (await InLibraryAsync(new SeriesIds(info.TmdbId, info.TvdbId), null, ct))
            throw new InvalidOperationException("Series is already in the library");
        var media = await settings.GetAsync<MediaManagementSettings>(ct);

        var series = new Core.Domain.Series
        {
            Title = info.Title,
            Path = string.Empty,
            QualityProfileId = request.QualityProfileId,
            Languages = request.Languages is null ? null : MediaLanguages.Clean(request.Languages),
            SeasonFolder = request.SeasonFolder,
            Monitored = request.Monitor != MonitorMode.None,
        };
        ApplyInfo(series, info);
        if (!string.IsNullOrWhiteSpace(request.Title)) SetTitle(series, request.Title);
        var roots = await db.RootFolders.AsNoTracking().Where(r => r.MediaType == MediaType.Series).Select(r => new { r.Path, r.LibraryId }).ToListAsync(ct);
        series.Path = LibraryPaths.ResolveItemFolder(roots.Select(r => r.Path).ToList(), request.RootFolderPath, request.ExistingPath,
            () => SeriesNaming.BuildSeriesFolder(series, media.SeriesFolderFormat));
        // The root folder decides the library the series is listed in.
        series.LibraryId = LibraryPaths.LibraryOf(roots.Select(r => (r.Path, r.LibraryId)), series.Path) ?? throw new InvalidOperationException($"{series.Path} is not in a library's root folder");
        if (await db.Series.AnyAsync(s => s.Path == series.Path, ct))
            throw new InvalidOperationException($"Another series already uses {series.Path}. Give this one a different title, e.g. \"{series.Title} ({series.Year})\".");

        foreach (var e in info.Episodes)
        {
            series.Episodes.Add(new Episode { TmdbId = e.TmdbId, TvdbId = e.TvdbId, SeasonNumber = e.SeasonNumber, EpisodeNumber = e.EpisodeNumber, Monitored = false });
            Update(series.Episodes[^1], e);
        }

        foreach (var number in series.Episodes.Select(e => e.SeasonNumber).Distinct().Order())
        {
            series.Seasons.Add(new Season { SeasonNumber = number, Monitored = false });
        }

        ApplyMonitorMode(series, request.Monitor, Today);
        await ApplyAlternateTitlesAsync(series, info, ct);
        await ApplySceneMappingAsync(series, ct);

        db.Series.Add(series);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Added series {Title} ({Episodes} episodes)", LogValue.Clean(series.Title), series.Episodes.Count);
        await eventHub.PublishAsync(EventNames.SeriesUpdated, new { series.Id }, ct);
        if (await MediaRequestUpdates.ApproveMatchingAsync(db, MediaType.Series, series.TmdbId, series.TvdbId, series.Id, ct, push) > 0)
        {
            await eventHub.PublishAsync(EventNames.RequestsUpdated, null, ct);
        }

        return series;
    }

    /// <summary>Sets season/episode monitoring for a newly added series. Specials are never monitored automatically.</summary>
    public static void ApplyMonitorMode(Core.Domain.Series series, MonitorMode mode, DateOnly today)
    {
        var regularSeasons = series.Seasons.Where(s => s.SeasonNumber > 0).Select(s => s.SeasonNumber).ToList();
        var first = regularSeasons.Count > 0 ? regularSeasons.Min() : 1;
        var latest = regularSeasons.Count > 0 ? regularSeasons.Max() : 1;

        foreach (var e in series.Episodes)
        {
            e.Monitored = e.SeasonNumber > 0 && EpisodeMonitored(e, mode, today, first, latest);
        }

        foreach (var season in series.Seasons)
        {
            season.Monitored = season.SeasonNumber > 0 && SeasonMonitored(series, season.SeasonNumber, mode, first, latest);
        }
    }

    private static bool EpisodeMonitored(Episode e, MonitorMode mode, DateOnly today, int first, int latest) => mode switch
    {
        MonitorMode.All or MonitorMode.Missing => true,
        MonitorMode.Future => e.AirDate is null || e.AirDate > today,
        MonitorMode.FirstSeason => e.SeasonNumber == first,
        MonitorMode.LatestSeason => e.SeasonNumber == latest,
        _ => false,
    };

    /// <summary>For <see cref="MonitorMode.Future"/>, a season is monitored when one of its episodes is (or it is the latest).</summary>
    private static bool SeasonMonitored(Core.Domain.Series series, int seasonNumber, MonitorMode mode, int first, int latest) => mode switch
    {
        MonitorMode.All or MonitorMode.Missing => true,
        MonitorMode.Future => series.Episodes.Any(e => e.SeasonNumber == seasonNumber && e.Monitored) || seasonNumber == latest,
        MonitorMode.FirstSeason => seasonNumber == first,
        MonitorMode.LatestSeason => seasonNumber == latest,
        _ => false,
    };

    /// <summary>
    /// Re-reads metadata and episodes from the configured source and rescans the series folder on disk.
    /// New episodes inherit their season's monitoring. After switching sources, episodes are matched by
    /// the new source's id when known, else by season/episode number.
    /// </summary>
    /// <summary>Updates the series' episodes from the metadata (matched by id, then by number), adding new ones; returns those it has.</summary>
    private static HashSet<Episode> MergeEpisodes(Core.Domain.Series series, IEnumerable<EpisodeInfo> episodes)
    {
        var byTmdb = series.Episodes.Where(e => e.TmdbId is not null).GroupBy(e => e.TmdbId!.Value).ToDictionary(g => g.Key, g => g.First());
        var byTvdb = series.Episodes.Where(e => e.TvdbId is not null).GroupBy(e => e.TvdbId!.Value).ToDictionary(g => g.Key, g => g.First());
        var seen = new HashSet<Episode>();
        foreach (var e in episodes)
        {
            var episode = ById(e.TmdbId, byTmdb) ?? ById(e.TvdbId, byTvdb);
            if (episode is not null && seen.Contains(episode)) episode = null;
            episode ??= series.Episodes.FirstOrDefault(x => x.SeasonNumber == e.SeasonNumber && x.EpisodeNumber == e.EpisodeNumber && !seen.Contains(x))
                ?? AddEpisode(series, e.SeasonNumber);

            episode.TmdbId = e.TmdbId ?? episode.TmdbId;
            episode.TvdbId = e.TvdbId ?? episode.TvdbId;
            episode.SeasonNumber = e.SeasonNumber;
            episode.EpisodeNumber = e.EpisodeNumber;
            Update(episode, e);
            seen.Add(episode);
        }

        return seen;
    }

    private static Episode? ById(int? id, Dictionary<int, Episode> episodes) => id is { } value ? episodes.GetValueOrDefault(value) : null;

    /// <summary>A new episode (and its season when new), monitored like the series and season.</summary>
    private static Episode AddEpisode(Core.Domain.Series series, int seasonNumber)
    {
        var season = series.Seasons.FirstOrDefault(s => s.SeasonNumber == seasonNumber);
        if (season is null)
        {
            season = new Season { SeasonNumber = seasonNumber, Monitored = series.Monitored && seasonNumber > 0 };
            series.Seasons.Add(season);
        }

        var episode = new Episode { Monitored = series.Monitored && season.Monitored && seasonNumber > 0 };
        series.Episodes.Add(episode);
        return episode;
    }

    public async Task RefreshAsync(Core.Domain.Series series, CancellationToken ct = default)
    {
        HashSet<Episode>? seen = null;
        MetadataException? metadataError = null;
        try
        {
            var info = await metadata.GetSeriesAsync(new SeriesIds(series.TmdbId, series.TvdbId), ct);
            if (await InLibraryAsync(new SeriesIds(info.TmdbId, info.TvdbId), series.Id, ct))
                throw new MetadataException($"{series.Title}: another series in the library has the same TMDB/TheTVDB id");
            ApplyInfo(series, info);

            // A show that suddenly has no episodes at all is more likely a faulty answer: keep those there are.
            var merged = MergeEpisodes(series, info.Episodes);
            seen = info.Episodes.Count > 0 ? merged : null;

            var titles = db.Entry(series).Collection(x => x.AlternateTitles);
            if (!titles.IsLoaded) await titles.LoadAsync(ct);
            await ApplyAlternateTitlesAsync(series, info, ct);
            await ApplySceneMappingAsync(series, ct);
            series.LastRefreshed = time.GetUtcNow();
        }
        catch (MetadataException ex)
        {
            metadataError = ex;
        }

        await RescanDiskCoreAsync(series, seen, ct);
        if (metadataError is not null) throw metadataError;
    }

    /// <summary>Syncs the series' episode files and sidecar/embedded subtitles with what is currently in <see cref="Core.Domain.Series.Path"/>.</summary>
    public Task RescanDiskAsync(Core.Domain.Series series, CancellationToken ct = default) =>
        RescanDiskCoreAsync(series, seen: null, ct);

    private async Task RescanDiskCoreAsync(Core.Domain.Series series, HashSet<Episode>? seen, CancellationToken ct)
    {
        var existingFiles = await db.EpisodeFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct);
        var historyEntries = new List<HistoryEntry>();
        var subtitlesChanged = false;
        var survivingFiles = new List<EpisodeFile>();

        foreach (var file in existingFiles)
        {
            var (survives, changed) = CheckKnownFile(series, file, historyEntries);
            subtitlesChanged |= changed;
            if (survives) survivingFiles.Add(file);
        }

        LinkCoveredEpisodes(series, survivingFiles);
        subtitlesChanged |= await ImportUntrackedAsync(series, survivingFiles, historyEntries, ct);
        foreach (var file in survivingFiles)
        {
            subtitlesChanged |= await SubtitleService.SyncEpisodeFileAsync(db, series.Path, file, ct);
        }

        if (seen is not null)
        {
            DropRemovedEpisodes(series, seen);
        }

        await db.SaveChangesAsync(ct);
        foreach (var entry in historyEntries)
        {
            await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        }

        if (subtitlesChanged)
        {
            await eventHub.PublishAsync(EventNames.SubtitlesUpdated, new { MovieId = (int?)null, SeriesId = (int?)series.Id }, ct);
        }

        await eventHub.PublishAsync(EventNames.SeriesUpdated, new { series.Id }, ct);
    }

    /// <summary>
    /// Drops a known file that is gone from disk or covers no episode, and refreshes one whose size changed.
    /// Survives: it is still the file of some episode; Changed: its subtitles may have changed.
    /// </summary>
    private (bool Survives, bool Changed) CheckKnownFile(Core.Domain.Series series, EpisodeFile file, List<HistoryEntry> historyEntries)
    {
        var fullPath = Path.Combine(series.Path, file.RelativePath);
        if (!File.Exists(fullPath))
        {
            foreach (var e in series.Episodes.Where(e => e.EpisodeFileId == file.Id))
            {
                e.EpisodeFileId = null;
                e.EpisodeFile = null;
            }

            db.EpisodeFiles.Remove(file);
            var deleted = new HistoryEntry
            {
                EventType = HistoryEventType.FileDeleted,
                SourceTitle = file.RelativePath,
                SeriesId = series.Id,
                QualityId = file.QualityId,
                Message = "File no longer on disk",
            };
            db.History.Add(deleted);
            historyEntries.Add(deleted);
            return (false, true);
        }

        if (!series.Episodes.Any(e => e.EpisodeFileId == file.Id))
        {
            db.EpisodeFiles.Remove(file);
            return (false, true);
        }

        var length = new FileInfo(fullPath).Length;
        if (file.Size == length) return (true, false);

        file.Size = length;
        var parsed = ReleaseParser.Parse(Path.GetFileName(fullPath));
        if (parsed.Quality != Qualities.Unknown) file.QualityId = parsed.Quality.Id;
        if (parsed.ReleaseGroup is not null) file.ReleaseGroup = parsed.ReleaseGroup;
        file.EmbeddedSubtitles = null;
        file.MediaInfo = null; // read again later, which also corrects the quality
        file.LastSubtitleSearch = null;
        file.SubtitlesNotFound = null;
        return (true, true);
    }

    /// <summary>A surviving multi-episode file may cover an episode that was just added from metadata.</summary>
    private static void LinkCoveredEpisodes(Core.Domain.Series series, List<EpisodeFile> files)
    {
        foreach (var file in files)
        {
            var fullPath = Path.Combine(series.Path, file.RelativePath);
            if (LibraryImport.SeriesLibraryImport.MatchEpisodes(series, fullPath).Episodes is not { } matched) continue;
            foreach (var ep in matched.Where(e => e.EpisodeFileId is null))
            {
                ep.EpisodeFileId = file.Id;
                ep.EpisodeFile = file;
            }
        }
    }

    /// <summary>Links the video files in the series folder that no episode has yet; true when any was imported.</summary>
    private async Task<bool> ImportUntrackedAsync(Core.Domain.Series series, List<EpisodeFile> knownFiles, List<HistoryEntry> historyEntries,
        CancellationToken ct)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var knownPaths = knownFiles
            .Select(f => MediaFolder.Normalize(Path.Combine(series.Path, f.RelativePath)))
            .ToHashSet(comparison);
        var untrackedFiles = MediaFolder.VideoFiles(series.Path)
            .Where(f => !knownPaths.Contains(MediaFolder.Normalize(f.Path)))
            .ToList();
        if (untrackedFiles.Count == 0) return false;

        var (linked, _) = await LibraryImport.SeriesLibraryImport.LinkFilesAsync(db, series, untrackedFiles, ct);
        if (linked.Count == 0) return false;

        var imported = new HistoryEntry
        {
            EventType = HistoryEventType.Imported,
            SourceTitle = Path.GetFileName(Path.TrimEndingDirectorySeparator(series.Path)),
            SeriesId = series.Id,
            Message = $"Imported existing files: {Codes(linked)}",
            Notice = new(Silent: true),
        };
        db.History.Add(imported);
        historyEntries.Add(imported);
        return true;
    }

    /// <summary>Episodes removed upstream are dropped unless we hold a file for them on disk.</summary>
    private void DropRemovedEpisodes(Core.Domain.Series series, HashSet<Episode> seen)
    {
        foreach (var gone in series.Episodes.Where(e => !seen.Contains(e) && e.EpisodeFileId is null).ToList())
        {
            series.Episodes.Remove(gone);
            db.Episodes.Remove(gone);
        }
    }

    /// <summary>Normalises a series' alternate title the way the decision engine compares series titles.</summary>
    public static string NormalizeTitle(string title) => SeriesNaming.NormalizedTitle(title);

    /// <summary>
    /// Replaces the series' metadata alternate titles with the ones from the metadata source in the languages worth
    /// keeping. <see cref="Core.Domain.Series.AlternateTitles"/> must be loaded. Does not save.
    /// </summary>
    private async Task ApplyAlternateTitlesAsync(Core.Domain.Series series, SeriesInfo info, CancellationToken ct)
    {
        var keep = await AlternateTitleLanguages.ForAsync(db, settings, series.Languages, info.OriginalLanguage, ct);
        var titles = AlternateTitles.Select(info.AlternateTitles, [series.Title, series.MetadataTitle], NormalizeTitle, keep);
        db.AlternateTitles.RemoveRange(AlternateTitles.Sync(series.AlternateTitles, AlternateTitleSource.Metadata, titles, NormalizeTitle));
    }

    /// <summary>
    /// Reads scene names and numbering from the selected provider (numbering only with metadata in TheTVDB's order, which it
    /// maps). The result is kept on the series until the next refresh; when the provider can't be reached or isn't loaded, the
    /// previous mapping stays. <see cref="Core.Domain.Series.AlternateTitles"/> must be loaded. Does not save.
    /// </summary>
    private async Task ApplySceneMappingAsync(Core.Domain.Series series, CancellationToken ct)
    {
        var meta = await settings.GetAsync<MetadataSettings>(ct);
        if (meta.SceneMappingProvider.Length == 0 || series.TvdbId is not { } tvdbId)
        {
            SceneNumbering.Apply(series.Episodes, []);
            db.AlternateTitles.RemoveRange(AlternateTitles.Sync(series.AlternateTitles, AlternateTitleSource.Scene, [], NormalizeTitle));
            return;
        }

        if (sceneMappings.Find(meta.SceneMappingProvider) is not { } provider)
        {
            logger.LogWarning("The scene mapping of {Title} stays as it is: the plugin of '{Provider}' isn't loaded", LogValue.Clean(series.Title), meta.SceneMappingProvider);
            return;
        }

        var values = meta.SceneMappingProviders.GetValueOrDefault(provider.Name) ?? [];
        try
        {
            var names = (await provider.GetNamesAsync(values, tvdbId, ct)).Select(n => new AlternateTitleInfo(n));
            var titles = AlternateTitles.Select(names, [series.Title, series.MetadataTitle], NormalizeTitle);
            db.AlternateTitles.RemoveRange(AlternateTitles.Sync(series.AlternateTitles, AlternateTitleSource.Scene, titles, NormalizeTitle));
            var mappings = await metadata.UsesTvdbOrderAsync(ct) ? await provider.GetMappingsAsync(values, tvdbId, ct) : [];
            SceneNumbering.Apply(series.Episodes, mappings);
        }
        catch (MetadataException ex)
        {
            logger.LogWarning("Could not read the scene mapping of {Title} from {Provider}: {Message}", LogValue.Clean(series.Title), provider.DisplayName, LogValue.Clean(ex.Message));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not read the scene mapping of {Title} from {Provider}: timed out", LogValue.Clean(series.Title), provider.DisplayName);
        }
    }

    /// <summary>True when another series (not <paramref name="exceptId"/>) has one of these ids.</summary>
    private Task<bool> InLibraryAsync(SeriesIds ids, int? exceptId, CancellationToken ct) =>
        db.Series.AnyAsync(s => s.Id != exceptId
            && ((ids.TmdbId != null && s.TmdbId == ids.TmdbId) || (ids.TvdbId != null && s.TvdbId == ids.TvdbId)), ct);

    private static void ApplyInfo(Core.Domain.Series s, SeriesInfo info)
    {
        s.TmdbId = info.TmdbId ?? s.TmdbId;
        s.TvdbId = info.TvdbId ?? s.TvdbId;
        // Keep a title the user edited; otherwise follow the metadata source.
        if (!HasCustomTitle(s)) s.Title = info.Title;
        s.MetadataTitle = info.Title;
        s.SortTitle = MediaTitles.SortTitle(s.Title);
        s.Year = info.Year;
        s.Overview = info.Overview;
        s.PosterUrl = info.PosterUrl ?? s.PosterUrl;
        s.FanartUrl = info.FanartUrl ?? s.FanartUrl;
        s.Network = info.Network;
        s.Runtime = info.Runtime;
        if (info.ImdbId is not null && info.ImdbId != s.ImdbId)
        {
            s.ImdbId = info.ImdbId;
            RatingsInfo.Reset(s); // scores of the old id; the ratings task looks the new one up
        }
        s.FirstAired = info.FirstAired;
        s.Status = info.Status?.ToLowerInvariant() switch
        {
            "ended" => SeriesStatus.Ended,
            "upcoming" => SeriesStatus.Upcoming,
            _ => SeriesStatus.Continuing,
        };
    }

    /// <summary>
    /// Counts a series' regular episodes through its seasons when none has an absolute number (TheTVDB lacks them for many
    /// shows; refreshes since then number them the same way). Does not save.
    /// </summary>
    public static async Task EnsureAbsoluteNumbersAsync(KrakarrDbContext db, int seriesId, CancellationToken ct)
    {
        var regular = db.Episodes.Where(e => e.SeriesId == seriesId && e.SeasonNumber > 0);
        if (await regular.AnyAsync(e => e.AbsoluteNumber != null, ct)) return;
        var number = 0;
        foreach (var episode in await regular.OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).ToListAsync(ct))
            episode.AbsoluteNumber = ++number;
    }

    private static void Update(Episode episode, EpisodeInfo e)
    {
        episode.AbsoluteNumber = e.AbsoluteNumber;
        episode.Title = e.Title;
        episode.Overview = e.Overview;
        episode.AirDate = e.AirDate;
        episode.Runtime = e.Runtime;
    }

    /// <summary>Longest title a user can give a series.</summary>
    public const int MaxTitleLength = 200;

    /// <summary>True when the user gave the series a title other than the metadata one.</summary>
    public static bool HasCustomTitle(Core.Domain.Series s) =>
        s.MetadataTitle.Length > 0 && !string.Equals(s.Title, s.MetadataTitle, StringComparison.Ordinal);

    /// <summary>
    /// Sets the user's title for the series. A blank title, or the metadata title itself, goes back to the metadata title.
    /// </summary>
    public static void SetTitle(Core.Domain.Series s, string title)
    {
        var trimmed = title.Trim();
        if (s.MetadataTitle.Length == 0) s.MetadataTitle = s.Title;
        s.Title = trimmed.Length == 0 ? s.MetadataTitle : trimmed;
        s.SortTitle = MediaTitles.SortTitle(s.Title);
    }

    // ---- Search & grab -----------------------------------------------------------------------

    /// <summary>Searches indexers for a season or a single episode and evaluates every release.</summary>
    /// <param name="requireMonitored">Automatic searches, which only grab monitored episodes.</param>
    public async Task<(IReadOnlyList<EpisodeDecision> Decisions, IReadOnlyList<IndexerError> Errors, IReadOnlyList<IndexerQueryStatus> Indexers)> SearchAsync(
        Core.Domain.Series series, int? seasonNumber, Episode? episode, bool requireMonitored, CancellationToken ct = default)
    {
        var season = episode?.SeasonNumber ?? seasonNumber;
        var result = await indexerSearch.SearchAsync(Criteria(series, season, episode), ct: ct);

        series.LastSearched = time.GetUtcNow();
        if (episode is not null) episode.LastSearched = series.LastSearched;
        await db.SaveChangesAsync(ct);

        var scope = new SearchScope(season, episode is null ? null : new HashSet<int> { episode.Id });
        var languages = (await settings.GetAsync<LanguageSettings>(ct)).For(series.Languages);
        var formats = await FormatsAsync(ct);
        var blocklist = await FailedDownloads.ForSeriesAsync(db, series.Id, ct);
        var decisions = EpisodeDecisionEngine.Evaluate(series, series.QualityProfile!, result.Releases, scope, requireMonitored, Today,
            new(languages, formats, blocklist, await RevisionRulesAsync(automatic: requireMonitored, ct)));
        return (decisions, result.Errors, result.Indexers);
    }

    /// <param name="automatic">Krakarr grabs the best release itself: a PROPER or REPACK then only replaces recent files.</param>
    private async Task<RevisionRules> RevisionRulesAsync(bool automatic, CancellationToken ct) =>
        RevisionRules.For(await settings.GetAsync<AutomationSettings>(ct), time.GetUtcNow(), automatic);

    /// <summary>Interactive search for a season or an episode that hands out evaluated releases as each indexer answers (see <see cref="SearchStream"/>).</summary>
    public async IAsyncEnumerable<SearchStreamEvent<EpisodeReleaseDto>> SearchStreamAsync(
        Core.Domain.Series series, int? seasonNumber, Episode? episode, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var season = episode?.SeasonNumber ?? seasonNumber;
        var scope = new SearchScope(season, episode is null ? null : new HashSet<int> { episode.Id });
        var languages = (await settings.GetAsync<LanguageSettings>(ct)).For(series.Languages);
        var formats = await FormatsAsync(ct);
        var blocklist = await FailedDownloads.ForSeriesAsync(db, series.Id, ct);

        var criteria = new ReleaseCriteria(languages, formats, blocklist, await RevisionRulesAsync(automatic: false, ct));
        var run = await indexerSearch.StartAsync(Criteria(series, season, episode), ct: ct);
        series.LastSearched = time.GetUtcNow();
        if (episode is not null) episode.LastSearched = series.LastSearched;
        await db.SaveChangesAsync(ct);

        var events = run.EventsAsync(
            releases => EpisodeDecisionEngine.Evaluate(series, series.QualityProfile!, releases, scope, requireMonitored: false, Today, criteria)
                .Select(EpisodeReleaseDto.From).ToList(),
            row => row.Release, ct);
        await foreach (var e in events) yield return e;
    }

    /// <summary>Search for a season or an episode, in the scene numbering releases use (see <see cref="SceneNumbering"/>).</summary>
    internal static SearchCriteria Criteria(Core.Domain.Series series, int? season, Episode? episode)
    {
        int? searchSeason = season, searchEpisode = null;
        if (episode is not null)
        {
            (searchSeason, searchEpisode) = SceneNumbering.SceneNumbers(episode);
        }
        else if (season is { } s)
        {
            searchSeason = SceneNumbering.SearchSeason(series.Episodes.Where(e => e.SeasonNumber == s), s);
        }

        return new SearchCriteria
        {
            Type = SearchType.Tv,
            Query = SeriesNaming.BaseTitle(series.Title),
            TvdbId = series.TvdbId,
            // Only fall back to the TMDB id: indexers that know both prefer it, but TV releases are mostly tagged by TVDB id.
            TmdbId = series.TvdbId is null ? series.TmdbId : null,
            Season = searchSeason,
            Episode = searchEpisode,
            AlternateTitles = series.AlternateTitles
                .Select(t => new AlternateTitleInfo(SeriesNaming.BaseTitle(t.Title), t.Language))
                .ToList(),
            ExtraCategories = series.Library?.SearchCategories ?? [],
            AbsoluteEpisode = series.UsesAbsoluteNumbering ? episode?.AbsoluteNumber : null,
            AirDate = series.UsesDailyNumbering ? episode?.AirDate : null,
            AirYears = series.UsesDailyNumbering && episode is null ? AirYears(series, season) : [],
        };
    }

    /// <summary>Years the season's episodes aired in, latest first: releases of a daily show name the date, not the season.</summary>
    private static List<int> AirYears(Core.Domain.Series series, int? season) => series.Episodes
        .Where(e => season is null || e.SeasonNumber == season)
        .Select(e => e.AirDate?.Year).OfType<int>().Distinct().OrderDescending().ToList();

    /// <summary>
    /// Automatic search: for each season with wanted episodes, search the season (packs and single episodes),
    /// grab the best non-overlapping releases, then search individually for episodes that are still missing.
    /// </summary>
    /// <param name="pause">Wait between one search and the next, for background searches in no hurry.</param>
    public async Task<string> AutoSearchAsync(int seriesId, int? seasonNumber, IReadOnlyCollection<int>? episodeIds, CancellationToken ct = default,
        TimeSpan pause = default)
    {
        using var activity = KrakarrTelemetry.StartActivity("series search");
        activity?.SetTag(KrakarrTelemetry.MediaTypeTag, "series");
        activity?.SetTag("krakarr.series.id", seriesId);
        activity?.SetTag("krakarr.search.season", seasonNumber);
        activity?.SetTag("krakarr.search.episodes", episodeIds?.Count);
        try
        {
            var result = await AutoSearchCoreAsync(seriesId, seasonNumber, episodeIds, pause, ct);
            activity?.SetTag("krakarr.search.result", result);
            return result;
        }
        catch (Exception ex)
        {
            activity.RecordException(ex);
            throw;
        }
    }

    private async Task<string> AutoSearchCoreAsync(int seriesId, int? seasonNumber, IReadOnlyCollection<int>? episodeIds, TimeSpan pause, CancellationToken ct)
    {
        var series = await LoadAsync(seriesId, ct) ?? throw new KeyNotFoundException($"Series {seriesId} not found");
        System.Diagnostics.Activity.Current?.SetTag("krakarr.series.title", series.Title);
        var profile = series.QualityProfile!;
        var busy = await ActiveEpisodeIdsAsync(ct);
        var formats = await FormatsAsync(ct);
        var wanted = series.Episodes
            .Where(e => EpisodeDecisionEngine.IsWanted(e, profile, Today, formats) && !busy.Contains(e.Id))
            .Where(e => seasonNumber is null || e.SeasonNumber == seasonNumber)
            .Where(e => episodeIds is null || episodeIds.Count == 0 || episodeIds.Contains(e.Id))
            .ToList();

        if (wanted.Count == 0)
        {
            return $"{series.Title}: nothing wanted";
        }

        var run = new AutoSearchRun([.. busy], pause);
        foreach (var season in wanted.GroupBy(e => e.SeasonNumber).OrderBy(g => g.Key))
        {
            var seasonWanted = season.ToList();
            // Single episodes are searched directly; several missing episodes trigger a season search first.
            await AutoSearchSeasonAsync(series, season.Key, seasonWanted, seasonWanted.Count > 1 || episodeIds is null or { Count: 0 }, run, ct);
        }

        return Outcome(series, wanted, run);
    }

    /// <summary>What an automatic search of a series has done so far.</summary>
    /// <param name="Covered">Episodes already downloading, or grabbed by this search.</param>
    /// <param name="Pause">Wait between one search and the next.</param>
    private sealed record AutoSearchRun(HashSet<int> Covered, TimeSpan Pause)
    {
        public List<string> Grabbed { get; } = [];
        public int Searches { get; set; }
        public int Errors { get; set; }
    }

    private async Task AutoSearchSeasonAsync(Core.Domain.Series series, int season, List<Episode> wanted, bool seasonFirst, AutoSearchRun run, CancellationToken ct)
    {
        if (seasonFirst)
        {
            await SearchAndGrabAsync(series, season, null, run, ct);
            // The season search was enough for these; the rest are marked by their own search below.
            foreach (var episode in wanted.Where(e => run.Covered.Contains(e.Id))) episode.LastSearched = series.LastSearched;
            await db.SaveChangesAsync(ct);
        }

        foreach (var episode in wanted.Where(e => !run.Covered.Contains(e.Id)).Take(20))
        {
            await SearchAndGrabAsync(series, null, episode, run, ct);
        }
    }

    private async Task SearchAndGrabAsync(Core.Domain.Series series, int? season, Episode? episode, AutoSearchRun run, CancellationToken ct)
    {
        if (run.Searches > 0 && run.Pause > TimeSpan.Zero) await Task.Delay(run.Pause, time, ct);
        run.Searches++;
        var (decisions, errors, _) = await SearchAsync(series, season, episode, requireMonitored: true, ct);
        run.Errors += errors.Count;
        await GrabSelectionAsync(series, decisions, run.Covered, run.Grabbed, ct);
    }

    private static string Outcome(Core.Domain.Series series, List<Episode> wanted, AutoSearchRun run)
    {
        var missing = wanted.Count(e => !run.Covered.Contains(e.Id));
        var suffix = run.Errors > 0 ? $" ({run.Errors} indexer error(s))" : string.Empty;
        return run.Grabbed.Count == 0
            ? $"{series.Title}: no acceptable releases for {wanted.Count} wanted episode(s){suffix}"
            : $"{series.Title}: grabbed {run.Grabbed.Count} release(s); {missing} episode(s) still missing{suffix}";
    }

    private async Task GrabSelectionAsync(Core.Domain.Series series, IReadOnlyList<EpisodeDecision> decisions, HashSet<int> covered, List<string> grabbed, CancellationToken ct)
    {
        foreach (var decision in EpisodeDecisionEngine.SelectGrabs(decisions, covered))
        {
            try
            {
                await GrabAsync(series, decision.Release, decision.Episodes, ct);
                grabbed.Add(decision.Release.Title);
                foreach (var e in decision.Episodes) covered.Add(e.Id);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or HttpRequestException)
            {
                logger.LogWarning("Could not grab {Release}: {Message}", decision.Release.Title, ex.Message);
            }
        }
    }

    public async Task<Download> GrabAsync(Core.Domain.Series series, ReleaseInfo release, IReadOnlyList<Episode> episodes, CancellationToken ct = default)
    {
        var parsed = ReleaseParser.Parse(release.Title);
        var quality = parsed.Quality;
        var download = await downloads.GrabAsync(release, new AddTorrentOptions
        {
            Category = "tv",
            MediaType = MediaType.Series,
            SeriesId = series.Id,
            EpisodeIds = episodes.Select(e => e.Id).ToList(),
            QualityId = quality.Id,
            Revision = parsed.Revision,
            DisplayName = release.Title,
        }, ct);

        var entry = new HistoryEntry
        {
            EventType = HistoryEventType.Grabbed,
            SourceTitle = release.Title,
            SeriesId = series.Id,
            QualityId = quality.Id,
            Indexer = release.IndexerName,
            Message = Codes(episodes),
            Notice = new(Episodes: Codes(episodes)),
        };
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);
        await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        logger.LogInformation("Grabbed {Release} for {Series} ({Episodes})", LogValue.Clean(release.Title), LogValue.Clean(series.Title), LogValue.Clean(entry.Message));
        return download;
    }

    /// <summary>Episodes currently being downloaded (not yet imported or failed).</summary>
    public async Task<HashSet<int>> ActiveEpisodeIdsAsync(CancellationToken ct = default)
    {
        var lists = await db.Downloads
            .Where(d => d.SeriesId != null && !d.Imported && d.ImportMessage == null)
            .Select(d => d.EpisodeIds)
            .ToListAsync(ct);
        return lists.SelectMany(l => l).ToHashSet();
    }

    public static string Codes(IEnumerable<Episode> episodes) =>
        string.Join(", ", episodes.GroupBy(e => e.SeasonNumber).OrderBy(g => g.Key)
            .Select(g => SeriesNaming.EpisodeCode(g.Key, g.Select(e => e.EpisodeNumber))));
}
