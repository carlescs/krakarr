using System.Diagnostics;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Core.MediaServers;
using Krakarr.Core.Push;
using Krakarr.Core.Telemetry;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Media;
using Krakarr.Media.CustomFormats;
using Krakarr.Media.Files;
using Krakarr.Media.Parsing;
using Krakarr.Subtitles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Series;

/// <summary>Imports completed series downloads: maps each video file to episodes, renames and hardlinks it.</summary>
public sealed class SeriesImportService(
    KrakarrDbContext db,
    SeriesService seriesService,
    ITorrentEngine engine,
    IFileTransfer fileTransfer,
    ISettingsService settings,
    IEventHub eventHub,
    IMediaServerNotifier mediaServers,
    IPushNotifier push,
    ILogger<SeriesImportService> logger,
    ArchiveExtractor archives,
    FailedDownloads? failedDownloads = null) : IScheduledTask, IManualImporter
{
    public MediaType MediaType => MediaType.Series;

    public string Name => "Import completed series downloads";
    public TimeSpan Interval => TimeSpan.FromSeconds(15);
    public TimeSpan InitialDelay => TimeSpan.FromSeconds(25);

    public Task ExecuteAsync(CancellationToken cancellationToken) =>
        DownloadImportRunner.ExecuteAsync(
            db, d => d.SeriesId != null, "series", ImportAsync,
            (d, msg, ct) => FinishAsync(d, null, [], [msg], ct), logger, cancellationToken);

    /// <summary>Drops extras and featurettes (below the minimum size) when real episodes exist.</summary>
    private static IReadOnlyList<(string Path, long Length)> EpisodeVideoFiles(IReadOnlyList<(string Path, long Length)> files, MediaManagementSettings media)
    {
        var minBytes = (long)media.MinimumVideoFileSizeMb * 1024 * 1024;
        return files.Any(f => f.Length >= minBytes) ? files.Where(f => f.Length >= minBytes).ToList() : files;
    }

    /// <summary>The library episodes a file covers, or why it covers none.</summary>
    private static (List<Episode>? Episodes, string? Problem) FileEpisodes(Core.Domain.Series series, ParsedRelease parsed)
    {
        if (series.UsesDailyNumbering && parsed is { IsDaily: true, AirDate: { } date })
        {
            var (aired, problem) = EpisodeDecisionEngine.FindByAirDate(series.Episodes, date);
            return aired is null ? (null, char.ToLowerInvariant(problem![0]) + problem[1..]) : ([aired], null);
        }

        if (series.UsesAbsoluteNumbering && parsed.IsAbsolute)
        {
            // Anime files numbered absolutely ("Show - 1071.mkv").
            var absolute = parsed.AbsoluteEpisodeNumbers.Select(n => EpisodeDecisionEngine.FindAbsolute(series.Episodes, n)).Distinct().ToList();
            return AllKnown(absolute)
                ? (absolute.Cast<Episode>().ToList(), null)
                : (null, $"absolute episode {string.Join(", ", parsed.AbsoluteEpisodeNumbers)} is not a known episode");
        }

        if (!parsed.IsEpisode || parsed.SeasonNumber is not { } season)
        {
            return (null, "could not determine the episode");
        }

        // Scene numbering first: the file is named like the release (see SceneNumbering).
        var episodes = parsed.EpisodeNumbers.Select(n => SceneNumbering.Find(series.Episodes, season, n)).Distinct().ToList();
        return AllKnown(episodes)
            ? (episodes.Cast<Episode>().ToList(), null)
            : (null, $"{SeriesNaming.EpisodeCode(season, parsed.EpisodeNumbers)} is not a known episode");
    }

    private static bool AllKnown(List<Episode?> episodes) => episodes.Count > 0 && episodes.All(e => e is not null);

    /// <summary>The file name's quality, else the grabbed one, else the release name's.</summary>
    private static Quality FileQuality(ParsedRelease parsed, Download download, ParsedRelease downloadParsed)
    {
        if (parsed.Quality != Qualities.Unknown) return parsed.Quality;
        return download.QualityId is > 0 and var qid ? Qualities.FindById(qid) : downloadParsed.Quality;
    }

    public async Task ImportAsync(Download download, CancellationToken ct)
    {
        var series = await seriesService.LoadAsync(download.SeriesId!.Value, ct);
        if (series is null)
        {
            await FinishAsync(download, null, [], ["Import failed: series no longer exists"], ct);
            return;
        }

        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var clientFiles = await engine.GetFilesAsync(download.InfoHash, ct);
        var files = EpisodeVideoFiles(DownloadContents.VideoFiles(clientFiles, download.SavePath, download.Name), media);

        UnpackedVideos? unpacked = null;
        try
        {
            if (files.Count == 0)
            {
                // Scene releases hold the episodes in RAR sets: import unpacked copies, the torrent keeps seeding the archives.
                unpacked = await archives.UnpackDownloadAsync(clientFiles, download.SavePath, download.Name, videos => WantedVideos(videos, media), ct);
                files = unpacked?.VideoFiles ?? [];
            }

            if (files.Count == 0)
            {
                // Fakes and empty releases: blocklist them so they are not grabbed again.
                var reason = DownloadContents.NoVideoReason(clientFiles, download.SavePath, download.Name);
                await FinishAsync(download, series, [], [$"Import failed: {reason}"], [], ct, blocklist: true);
                return;
            }

            await ImportFilesAsync(download, series, files, unpacked is null ? null : TransferMode.Move, media, ct);
        }
        catch (ArchiveException ex)
        {
            await FinishAsync(download, series, [], [$"Import failed: {ex.Message}"], [], ct, blocklist: ex.BadRelease);
        }
        finally
        {
            unpacked?.Dispose();
        }
    }

    private static IEnumerable<ArchivedVideo> WantedVideos(IReadOnlyList<ArchivedVideo> videos, MediaManagementSettings media)
    {
        var minBytes = (long)media.MinimumVideoFileSizeMb * 1024 * 1024;
        return videos.Any(v => v.Size >= minBytes) ? videos.Where(v => v.Size >= minBytes) : videos;
    }

    /// <param name="mode">How the files go into the library; null = as the settings say.</param>
    private async Task ImportFilesAsync(Download download, Core.Domain.Series series, IReadOnlyList<(string Path, long Length)> files, TransferMode? mode,
        MediaManagementSettings media, CancellationToken ct)
    {
        var run = new FileImportRun(series, download, ReleaseParser.Parse(download.Name), files.Count == 1,
            media, (await settings.GetAsync<LanguageSettings>(ct)).For(series.Languages), mode);
        var samples = 0;
        foreach (var (path, _) in files)
        {
            if (await ImportVideoAsync(run, path, ct) == FileOutcome.Sample) samples++;
        }

        // Only samples (too short to be the episodes): the release is bad.
        await FinishAsync(download, series, run.Imported, run.Problems, run.Notes, ct, blocklist: run.Imported.Count == 0 && samples == files.Count);
    }

    /// <summary>What one import is working with, and what it found so far.</summary>
    private sealed record FileImportRun(Core.Domain.Series Series, Download Download, ParsedRelease DownloadParsed, bool SingleFile,
        MediaManagementSettings Media, IReadOnlyList<string> WantedLanguages, TransferMode? Mode)
    {
        public List<Episode> Imported { get; } = [];
        public List<string> Problems { get; } = [];
        public List<string> Notes { get; } = [];
    }

    /// <summary>One video file to import, and what is known about it.</summary>
    /// <param name="ReleaseName">The release it came in, whose name carries the tags (service, audio, HDR) a pack's file names often drop.</param>
    /// <param name="Mode">How it goes into the library; null = as the settings say.</param>
    private sealed record EpisodeFileSource(List<Episode> Episodes, string Path, Quality Quality, string? ReleaseGroup, string SceneName,
        MediaInfo MediaInfo, MediaInfoSummary? Summary, string ReleaseName, string? Indexer, TransferMode? Mode,
        IReadOnlyList<string>? Languages = null, IReadOnlySet<string>? Reserved = null, int? Revision = null);

    private enum FileOutcome { Imported, Skipped, Sample }

    /// <summary>Imports one video file of the download, noting why it was skipped if it was.</summary>
    private async Task<FileOutcome> ImportVideoAsync(FileImportRun run, string path, CancellationToken ct)
    {
        var (series, download, downloadParsed) = (run.Series, run.Download, run.DownloadParsed);
        var fileName = Path.GetFileName(path);
        var parsed = ReleaseParser.Parse(fileName);
        if (!EpisodeDecisionEngine.NamesEpisodes(parsed, series.EffectiveNumbering) && run.SingleFile)
        {
            parsed = downloadParsed; // single file with an uninformative name: trust the release name
        }

        var (targets, problem) = FileEpisodes(series, parsed);
        if (targets is null)
        {
            run.Problems.Add($"{fileName}: {problem}");
            return FileOutcome.Skipped;
        }

        var quality = FileQuality(parsed, download, downloadParsed);

        // The headers tell the real resolution and length: a fake "2160p" is judged as what it is, and samples are refused.
        var mediaInfo = await MediaInfoReader.ReadAsync(path, ct);
        var summary = MediaInfoSummary.From(mediaInfo);
        quality = MediaInfoChecks.Correct(quality, summary);
        if (MediaInfoChecks.TooShort(summary, Runtime(series, targets)) is { } tooShort)
        {
            run.Problems.Add($"{fileName}: {tooShort}");
            return FileOutcome.Sample;
        }

        var better = targets.Where(e => e.EpisodeFile is { } f && Qualities.FindById(f.QualityId).Weight > quality.Weight).ToList();
        if (better.Count > 0)
        {
            run.Problems.Add($"{fileName}: existing file is better for {SeriesService.Codes(better)}");
            return FileOutcome.Skipped;
        }

        // Keep the file's own release name when it is informative (season packs), for subtitle matching later.
        var sceneName = ReleaseParser.Parse(fileName) is { IsEpisode: true } or { IsDaily: true } ? Path.GetFileNameWithoutExtension(fileName) : download.Name;
        await ImportFileAsync(series, new(targets, path, quality, parsed.ReleaseGroup ?? downloadParsed.ReleaseGroup, sceneName, mediaInfo, summary,
            download.Name, download.IndexerName, run.Mode, Revision: download.Revision), run.Media, ct);
        if (MediaInfoChecks.Mislabelled(summary, sceneName) is { } mislabelled) run.Notes.Add($"{fileName}: {mislabelled}");
        if (MediaInfoChecks.UnwantedAudio(summary, run.WantedLanguages) is { } audio) run.Notes.Add($"{fileName}: {audio}");
        run.Imported.AddRange(targets);
        return FileOutcome.Imported;
    }

    /// <summary>Runtime the file should roughly have: its episodes' runtimes, or the series runtime where an episode has none.</summary>
    private static int Runtime(Core.Domain.Series series, IReadOnlyList<Episode> episodes) =>
        episodes.Sum(e => e.Runtime > 0 ? e.Runtime : series.Runtime);

    /// <summary>Episodes whose file the running import replaced: an import that only replaced files is an upgrade.</summary>
    private readonly HashSet<int> _replaced = [];

    /// <summary>What to tell about an import of <paramref name="episodes"/>, and starts afresh for the next one.</summary>
    private HistoryNotice TakeNotice(List<Episode> episodes)
    {
        var upgrade = episodes.TrueForAll(e => _replaced.Contains(e.Id));
        _replaced.Clear();
        return new(upgrade, SeriesService.Codes(episodes));
    }

    /// <summary>The highest revision known of a file: the grabbed release's, its torrent's name (a PROPER pack's files often lack the tag) or its own.</summary>
    private static int RevisionOf(EpisodeFileSource source) => Math.Max(source.Revision ?? 1,
        Math.Max(ReleaseParser.Parse(source.SceneName).Revision, ReleaseParser.Parse(source.ReleaseName).Revision));

    /// <summary>Puts one video in the series folder in place of the files its episodes had. Returns where it went and how.</summary>
    private async Task<(string Destination, TransferMode Mode)> ImportFileAsync(Core.Domain.Series series, EpisodeFileSource source, MediaManagementSettings media,
        CancellationToken ct)
    {
        var (episodes, sourcePath, quality, releaseGroup) = (source.Episodes, source.Path, source.Quality, source.ReleaseGroup);
        var season = episodes[0].SeasonNumber;
        var ext = Path.GetExtension(sourcePath);
        var fileName = media.RenameFiles
            ? SeriesNaming.BuildEpisodeFileName(series, episodes, quality, releaseGroup, media, ext, source.Summary)
            : Path.GetFileName(sourcePath);
        var relative = series.SeasonFolder ? Path.Combine(SeriesNaming.BuildSeasonFolder(season, media.SeasonFolderFormat), fileName) : fileName;
        var destination = Path.Combine(series.Path, relative);
        LibraryPlacement.EnsureNotReserved(sourcePath, destination, source.Reserved);

        // Replace existing files of these episodes (upgrade).
        var bin = RecycleBin.From(media);
        foreach (var old in episodes.Select(e => e.EpisodeFile).OfType<EpisodeFile>().DistinctBy(f => f.Id).ToList())
        {
            // Its subtitles go with it; their rows cascade with the EpisodeFile.
            bin.RemoveVideo(series.Path, Path.Combine(series.Path, old.RelativePath));

            foreach (var e in series.Episodes.Where(e => e.EpisodeFileId == old.Id))
            {
                _replaced.Add(e.Id);
                e.EpisodeFileId = null;
                e.EpisodeFile = null;
            }

            db.EpisodeFiles.Remove(old);
        }

        var mode = LibraryPlacement.Place(fileTransfer, bin, series.Path, sourcePath, destination,
            source.Mode ?? (media.UseHardlinks ? TransferMode.HardLink : TransferMode.Copy));
        var episodeFile = new EpisodeFile
        {
            SeriesId = series.Id,
            SeasonNumber = season,
            RelativePath = relative,
            Size = new FileInfo(destination).Length,
            QualityId = quality.Id,
            ReleaseGroup = releaseGroup,
            SceneName = source.SceneName,
            Revision = RevisionOf(source),
            MediaInfo = MediaInfoSummary.Serialize(source.Summary),
            EmbeddedSubtitles = EmbeddedSubtitleList.Format(EmbeddedSubtitleList.FromTracks(source.MediaInfo.Subtitles)),
        };
        LibraryFileFormats.Apply(episodeFile, await seriesService.FormatsAsync(ct), series.QualityProfile, source.ReleaseName, source.Indexer, source.Languages);
        db.EpisodeFiles.Add(episodeFile);
        await db.SaveChangesAsync(ct);

        foreach (var e in episodes)
        {
            e.EpisodeFileId = episodeFile.Id;
            e.EpisodeFile = episodeFile;
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Imported {Source} to {Destination} ({Mode})", sourcePath, destination, mode);
        await DeleteUntrackedCopiesAsync(series, episodes, bin, source.Reserved, ct);
        mediaServers.PathChanged(Path.GetDirectoryName(destination) ?? series.Path);
        return (destination, mode);
    }

    /// <summary>
    /// Deletes other copies of the just-imported episodes that sit in the series folder without being in the library (a file
    /// that was never linked, or a second copy a rescan skipped): the upgrade replaces them as it replaces the linked file.
    /// Only files that hold nothing but these episodes go; anything else is left for the user (series page, "Not in the library").
    /// </summary>
    /// <param name="reserved">Files the user is importing as something else, whatever their names say.</param>
    private async Task DeleteUntrackedCopiesAsync(Core.Domain.Series series, List<Episode> episodes, RecycleBin bin, IReadOnlySet<string>? reserved,
        CancellationToken ct)
    {
        var replaced = episodes.Select(e => e.Id).ToHashSet();
        var history = new List<HistoryEntry>();
        foreach (var file in await UntrackedEpisodeFiles.ListAsync(db, series, ct))
        {
            if (file.Episodes is not { Count: > 0 } held || !held.All(e => replaced.Contains(e.Id))) continue;
            if (reserved?.Contains(MediaFolder.Normalize(file.Path)) == true) continue;
            try
            {
                LibraryFiles.DeleteVideo(series.Path, file.RelativePath, bin);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not delete the replaced file {Path}", file.Path);
                continue;
            }

            logger.LogInformation("Deleted {Path}: another copy of {Episodes}, replaced by the import", file.Path, SeriesService.Codes(held));
            mediaServers.PathChanged(Path.GetDirectoryName(file.Path) ?? series.Path);
            var entry = new HistoryEntry
            {
                EventType = HistoryEventType.FileDeleted,
                SourceTitle = file.RelativePath,
                SeriesId = series.Id,
                QualityId = file.Quality.Id,
                Message = "Replaced by upgrade (file was not in the library)",
            };
            db.History.Add(entry);
            history.Add(entry);
        }

        if (history.Count == 0) return;
        await db.SaveChangesAsync(ct);
        foreach (var entry in history) await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
    }

    /// <summary>Normalised titles of the library's series, read once per scan of a folder or download.</summary>
    private List<(int Id, int Year, string Title, string MetadataTitle)>? _titles;

    /// <summary>The series matched last: a season's files all ask for the same one.</summary>
    private Core.Domain.Series? _lastMatched;

    public async Task<ManualImportMatch?> MatchAsync(ManualImportProbe file, CancellationToken ct = default)
    {
        if ((file.TitleId ?? await FindSeriesAsync(file.Release, ct)) is not { } id) return null;
        if (_lastMatched?.Id != id)
        {
            db.ChangeTracker.Clear(); // only reading: don't keep every series of a folder tracked
            _lastMatched = await seriesService.LoadAsync(id, ct);
        }

        if (_lastMatched is not { } series) return null;
        var rejections = new List<string>();
        var (episodes, problem) = FileEpisodes(series, file.Release);
        if (episodes is null)
        {
            rejections.Add($"{char.ToUpperInvariant(problem![0])}{problem[1..]}");
        }
        else
        {
            if (MediaInfoChecks.TooShort(file.MediaInfo, Runtime(series, episodes)) is { } tooShort) rejections.Add(tooShort);
            var better = episodes.Where(e => e.EpisodeFile is { } f && Qualities.FindById(f.QualityId).Weight > file.Quality.Weight).ToList();
            if (better.Count > 0) rejections.Add($"The existing file is better for {SeriesService.Codes(better)}");
        }

        var wanted = (await settings.GetAsync<LanguageSettings>(ct)).For(series.Languages);
        var warnings = new[] { MediaInfoChecks.Mislabelled(file.MediaInfo, file.Release.ReleaseTitle), MediaInfoChecks.UnwantedAudio(file.MediaInfo, wanted) };
        return new ManualImportMatch(series.Id, series.Title, series.Year,
            (episodes ?? []).Select(e => new ManualImportEpisode(e.Id, SeriesNaming.EpisodeCode(e.SeasonNumber, [e.EpisodeNumber]))).ToList(),
            rejections, warnings.OfType<string>().ToList());
    }

    private async Task<int?> FindSeriesAsync(ParsedRelease release, CancellationToken ct)
    {
        if (release.SeasonNumber is null && !release.IsAbsolute && !release.IsDaily) return null; // not named like an episode
        var title = ReleaseParser.NormalizeTitle(release.Title);
        if (title.Length == 0) return null;
        _titles ??= (await db.Series.AsNoTracking().Select(s => new { s.Id, s.Year, s.Title, s.MetadataTitle }).ToListAsync(ct))
            .Select(s => (s.Id, s.Year, SeriesNaming.NormalizedTitle(s.Title), SeriesNaming.NormalizedTitle(s.MetadataTitle))).ToList();
        var alternates = (await SeriesRssSyncTask.AlternateTitleMatchesAsync(db, [title], ct)).Select(g => g.Key).ToHashSet();
        var named = _titles.Where(s => s.Title == title || s.MetadataTitle == title || alternates.Contains(s.Id)).ToList();
        // Two series of one name (a reboot): only the year in the release tells which.
        if (named.Count > 1 && release.Year is { } year) named = named.Where(s => s.Year == year).ToList();
        return named.Count == 1 ? named[0].Id : null;
    }

    public async Task<string?> CheckAsync(ManualImportChoice choice, CancellationToken ct = default)
    {
        if (!await db.Series.AnyAsync(s => s.Id == choice.TitleId, ct)) return "The series no longer exists";
        var ids = choice.EpisodeIds.Distinct().ToList();
        if (ids.Count == 0) return "Choose the episodes of each series file";
        var seasons = await db.Episodes.AsNoTracking().Where(e => e.SeriesId == choice.TitleId && ids.Contains(e.Id)).Select(e => e.SeasonNumber).ToListAsync(ct);
        if (seasons.Count != ids.Count) return "Some episodes don't belong to the series";
        return seasons.Distinct().Count() == 1 ? null : "A file can only hold episodes of one season";
    }

    public async Task ImportAsync(ManualImportSource source, ManualImportChoice choice, CancellationToken ct = default)
    {
        if (await CheckAsync(choice, ct) is { } problem) throw new InvalidOperationException(problem);
        var series = await seriesService.LoadAsync(choice.TitleId, ct) ?? throw new InvalidOperationException("The series no longer exists");
        var episodes = series.Episodes.Where(e => choice.EpisodeIds.Contains(e.Id)).OrderBy(e => e.EpisodeNumber).ToList();
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var mediaInfo = await MediaInfoReader.ReadAsync(source.Path, ct);
        var ownName = Path.GetFileNameWithoutExtension(source.Path);
        var (destination, mode) = await ImportFileAsync(series, new(episodes, source.Path, choice.Quality, choice.ReleaseGroup,
            ReleaseParser.Parse(ownName) is { IsEpisode: true } or { IsDaily: true } ? ownName : source.ReleaseName, mediaInfo, MediaInfoSummary.From(mediaInfo),
            source.ReleaseName, source.Indexer, source.Mode, choice.Languages, source.Reserved), media, ct);

        var codes = SeriesService.Codes(episodes);
        var entry = new HistoryEntry
        {
            EventType = HistoryEventType.Imported,
            SourceTitle = source.ReleaseName,
            SeriesId = series.Id,
            QualityId = choice.Quality.Id,
            Indexer = source.Indexer,
            Message = $"Manual import of {codes}: {mode} → {destination}",
            Notice = TakeNotice(episodes),
        };
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);
        await eventHub.PublishAsync(EventNames.SeriesUpdated, new { series.Id }, ct);
        await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        push.Send(new PushMessage(PushKind.Imported, series.Title, $"{codes} downloaded" + (choice.Quality == Qualities.Unknown ? string.Empty : $" in {choice.Quality.Name}"), $"/series/{series.Id}",
            $"series-{series.Id}", SeriesId: series.Id));
    }

    private Task FinishAsync(Download download, Core.Domain.Series? series, List<Episode> imported, List<string> problems, CancellationToken ct) =>
        FinishAsync(download, series, imported, problems, [], ct);

    /// <param name="notes">Media info warnings about imported files, added to the history entry.</param>
    /// <param name="blocklist">Nothing was imported because the release itself is bad: blocklist it and, when enabled, search for another.</param>
    private async Task FinishAsync(Download download, Core.Domain.Series? series, List<Episode> imported, List<string> problems, List<string> notes,
        CancellationToken ct, bool blocklist = false)
    {
        HistoryEntry entry;
        if (imported.Count > 0)
        {
            download.Imported = true;
            download.ImportedAt = DateTimeOffset.UtcNow;
            entry = new HistoryEntry
            {
                EventType = HistoryEventType.Imported,
                SourceTitle = download.Name,
                SeriesId = download.SeriesId,
                QualityId = download.QualityId,
                Indexer = download.IndexerName,
                Message = $"Imported {SeriesService.Codes(imported)}" + (problems.Count > 0 ? $" · skipped: {string.Join("; ", problems)}" : string.Empty)
                    + (notes.Count > 0 ? $" · {string.Join("; ", notes)}" : string.Empty),
                Notice = TakeNotice(imported),
            };
        }
        else
        {
            download.ImportMessage = problems.Count == 1 && problems[0].StartsWith("Import failed", StringComparison.Ordinal)
                ? problems[0]
                : $"Import failed: {string.Join("; ", problems)}";
            entry = new HistoryEntry
            {
                EventType = HistoryEventType.DownloadFailed,
                SourceTitle = download.Name,
                SeriesId = download.SeriesId,
                QualityId = download.QualityId,
                Indexer = download.IndexerName,
                Message = download.ImportMessage,
            };
            logger.LogWarning("{Message} ({Name})", download.ImportMessage, download.Name);
        }

        db.History.Add(entry);
        await db.SaveChangesAsync(ct);
        if (download.Imported) engine.MarkImported(download.InfoHash);
        if (series is not null) await eventHub.PublishAsync(EventNames.SeriesUpdated, new { series.Id }, ct);
        await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        push.Send(PushFor(download, series, imported));
        if (blocklist && !download.Imported && failedDownloads is not null)
        {
            await failedDownloads.BlocklistAsync(download, download.ImportMessage!, ct: ct);
        }
    }

    private static PushMessage PushFor(Download download, Core.Domain.Series? series, List<Episode> imported)
    {
        if (!download.Imported || series is null)
        {
            return new PushMessage(PushKind.ImportFailed, download.Name, download.ImportMessage, "/activity", $"failed-{download.Id}",
                SeriesId: download.SeriesId);
        }

        var quality = download.QualityId is { } qid && qid > 0 ? Qualities.FindById(qid) : Qualities.Unknown;
        var body = $"{SeriesService.Codes(imported)} downloaded" + (quality == Qualities.Unknown ? string.Empty : $" in {quality.Name}");
        return new PushMessage(PushKind.Imported, series.Title, body, $"/series/{series.Id}", $"import-{download.Id}", SeriesId: series.Id);
    }
}
