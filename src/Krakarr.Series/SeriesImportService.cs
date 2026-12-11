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
    FailedDownloads? failedDownloads = null) : IScheduledTask
{
    public string Name => "Import completed series downloads";
    public TimeSpan Interval => TimeSpan.FromSeconds(15);
    public TimeSpan InitialDelay => TimeSpan.FromSeconds(25);

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var pending = await db.Downloads
            .Where(d => d.SeriesId != null && d.CompletedAt != null && !d.Imported && d.ImportMessage == null)
            .ToListAsync(cancellationToken);

        foreach (var download in pending)
        {
            using var activity = KrakarrTelemetry.ActivitySource.StartActivity("import series", ActivityKind.Internal, parentContext: default);
            activity?.SetTag(KrakarrTelemetry.MediaTypeTag, "series");
            activity?.SetTag("krakarr.download.name", download.Name);
            activity?.SetTag("krakarr.download.info_hash", download.InfoHash);
            activity?.SetTag(KrakarrTelemetry.IndexerTag, download.IndexerName);
            try
            {
                await ImportAsync(download, cancellationToken);
                activity?.SetTag("krakarr.import.message", download.ImportMessage);
                if (!download.Imported) activity?.SetStatus(ActivityStatusCode.Error, download.ImportMessage);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                activity.RecordException(ex);
                logger.LogError(ex, "Import of {Name} failed", download.Name);
                await FinishAsync(download, null, [], [$"Import failed: {ex.Message}"], cancellationToken);
            }
        }
    }

    /// <summary>Drops extras and featurettes (below the minimum size) when real episodes exist.</summary>
    private static IReadOnlyList<(string Path, long Length)> EpisodeVideoFiles(IReadOnlyList<(string Path, long Length)> files, MediaManagementSettings media)
    {
        var minBytes = (long)media.MinimumVideoFileSizeMb * 1024 * 1024;
        return files.Any(f => f.Length >= minBytes) ? files.Where(f => f.Length >= minBytes).ToList() : files;
    }

    /// <summary>The library episodes a file covers, or why it covers none.</summary>
    private static (List<Episode>? Episodes, string? Problem) FileEpisodes(Core.Domain.Series series, ParsedRelease parsed, bool absoluteNumbering)
    {
        if (absoluteNumbering && parsed.IsAbsolute)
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

        if (files.Count == 0)
        {
            // Fakes, password-protected archives and empty releases: blocklist them so they are not grabbed again.
            var reason = DownloadContents.NoVideoReason(clientFiles, download.SavePath, download.Name);
            await FinishAsync(download, series, [], [$"Import failed: {reason}"], [], ct, blocklist: true);
            return;
        }

        var run = new FileImportRun(series, download, ReleaseParser.Parse(download.Name), files.Count == 1,
            EpisodeDecisionEngine.UsesAbsoluteNumbering(series), media, (await settings.GetAsync<LanguageSettings>(ct)).For(series.Languages));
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
        bool AbsoluteNumbering, MediaManagementSettings Media, IReadOnlyList<string> WantedLanguages)
    {
        public List<Episode> Imported { get; } = [];
        public List<string> Problems { get; } = [];
        public List<string> Notes { get; } = [];
    }

    private enum FileOutcome { Imported, Skipped, Sample }

    /// <summary>Imports one video file of the download, noting why it was skipped if it was.</summary>
    private async Task<FileOutcome> ImportVideoAsync(FileImportRun run, string path, CancellationToken ct)
    {
        var (series, download, downloadParsed) = (run.Series, run.Download, run.DownloadParsed);
        var fileName = Path.GetFileName(path);
        var parsed = ReleaseParser.Parse(fileName);
        if (!IsEpisode(parsed, run.AbsoluteNumbering) && run.SingleFile)
        {
            parsed = downloadParsed; // single file with an uninformative name: trust the release name
        }

        var (targets, problem) = FileEpisodes(series, parsed, run.AbsoluteNumbering);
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
        var sceneName = ReleaseParser.Parse(fileName).IsEpisode ? Path.GetFileNameWithoutExtension(fileName) : download.Name;
        await ImportFileAsync(series, targets, path, quality, parsed.ReleaseGroup ?? downloadParsed.ReleaseGroup, sceneName, mediaInfo, summary, run.Media, download, ct);
        if (MediaInfoChecks.Mislabelled(summary, sceneName) is { } mislabelled) run.Notes.Add($"{fileName}: {mislabelled}");
        if (MediaInfoChecks.UnwantedAudio(summary, run.WantedLanguages) is { } audio) run.Notes.Add($"{fileName}: {audio}");
        run.Imported.AddRange(targets);
        return FileOutcome.Imported;
    }

    /// <summary>Runtime the file should roughly have: its episodes' runtimes, or the series runtime where an episode has none.</summary>
    private static int Runtime(Core.Domain.Series series, IReadOnlyList<Episode> episodes) =>
        episodes.Sum(e => e.Runtime > 0 ? e.Runtime : series.Runtime);

    private async Task ImportFileAsync(
        Core.Domain.Series series, List<Episode> episodes, string sourcePath, Quality quality, string? releaseGroup, string sceneName,
        MediaInfo mediaInfo, MediaInfoSummary? summary, MediaManagementSettings media, Download download, CancellationToken ct)
    {
        var season = episodes[0].SeasonNumber;
        var ext = Path.GetExtension(sourcePath);
        var fileName = media.RenameFiles
            ? SeriesNaming.BuildEpisodeFileName(series, episodes, quality, releaseGroup, media.EpisodeFileFormat, ext, summary)
            : Path.GetFileName(sourcePath);
        var relative = series.SeasonFolder ? Path.Combine(SeriesNaming.BuildSeasonFolder(season, media.SeasonFolderFormat), fileName) : fileName;
        var destination = Path.Combine(series.Path, relative);

        // Replace existing files of these episodes (upgrade).
        foreach (var old in episodes.Select(e => e.EpisodeFile).OfType<EpisodeFile>().DistinctBy(f => f.Id).ToList())
        {
            var oldPath = Path.Combine(series.Path, old.RelativePath);
            if (File.Exists(oldPath) && !string.Equals(oldPath, destination, StringComparison.Ordinal))
            {
                File.Delete(oldPath);
            }

            SidecarFiles.DeleteFor(oldPath); // subtitles of the old file; rows cascade with the EpisodeFile

            foreach (var e in series.Episodes.Where(e => e.EpisodeFileId == old.Id))
            {
                e.EpisodeFileId = null;
                e.EpisodeFile = null;
            }

            db.EpisodeFiles.Remove(old);
        }

        var mode = fileTransfer.Transfer(sourcePath, destination, media.UseHardlinks ? TransferMode.HardLink : TransferMode.Copy);
        var episodeFile = new EpisodeFile
        {
            SeriesId = series.Id,
            SeasonNumber = season,
            RelativePath = relative,
            Size = new FileInfo(destination).Length,
            QualityId = quality.Id,
            ReleaseGroup = releaseGroup,
            SceneName = sceneName,
            MediaInfo = MediaInfoSummary.Serialize(summary),
            EmbeddedSubtitles = EmbeddedSubtitleList.Format(EmbeddedSubtitleList.FromTracks(mediaInfo.Subtitles)),
        };
        // Formats come from the grabbed release's name, which carries the tags (service, audio, HDR) a pack's file names often drop.
        LibraryFileFormats.Apply(episodeFile, await seriesService.FormatsAsync(ct), series.QualityProfile, download.Name, download.IndexerName);
        db.EpisodeFiles.Add(episodeFile);
        await db.SaveChangesAsync(ct);

        foreach (var e in episodes)
        {
            e.EpisodeFileId = episodeFile.Id;
            e.EpisodeFile = episodeFile;
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Imported {Source} to {Destination} ({Mode})", sourcePath, destination, mode);
        await DeleteUntrackedCopiesAsync(series, episodes, ct);
        mediaServers.PathChanged(Path.GetDirectoryName(destination) ?? series.Path);
    }

    /// <summary>
    /// Deletes other copies of the just-imported episodes that sit in the series folder without being in the library (a file
    /// that was never linked, or a second copy a rescan skipped): the upgrade replaces them as it replaces the linked file.
    /// Only files that hold nothing but these episodes go; anything else is left for the user (series page, "Not in the library").
    /// </summary>
    private async Task DeleteUntrackedCopiesAsync(Core.Domain.Series series, List<Episode> episodes, CancellationToken ct)
    {
        var replaced = episodes.Select(e => e.Id).ToHashSet();
        var history = new List<HistoryEntry>();
        foreach (var file in await UntrackedEpisodeFiles.ListAsync(db, series, ct))
        {
            if (file.Episodes is not { Count: > 0 } held || !held.All(e => replaced.Contains(e.Id))) continue;
            try
            {
                LibraryFiles.DeleteVideo(series.Path, file.RelativePath);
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

    private static bool IsEpisode(ParsedRelease parsed, bool absoluteNumbering) => parsed.IsEpisode || (absoluteNumbering && parsed.IsAbsolute);
}
