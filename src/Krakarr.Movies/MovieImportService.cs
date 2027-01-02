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

namespace Krakarr.Movies;

/// <summary>Imports completed movie downloads into the library (hardlink + rename).</summary>
public sealed class MovieImportService(
    KrakarrDbContext db,
    ITorrentEngine engine,
    IFileTransfer fileTransfer,
    ISettingsService settings,
    IEventHub eventHub,
    IMediaServerNotifier mediaServers,
    IPushNotifier push,
    ILogger<MovieImportService> logger,
    ArchiveExtractor archives,
    CustomFormatCache? formatCache = null,
    FailedDownloads? failedDownloads = null) : IScheduledTask, IManualImporter
{
    public MediaType MediaType => MediaType.Movie;

    public string Name => "Import completed movie downloads";
    public TimeSpan Interval => TimeSpan.FromSeconds(15);
    public TimeSpan InitialDelay => TimeSpan.FromSeconds(20);

    public Task ExecuteAsync(CancellationToken cancellationToken) =>
        DownloadImportRunner.ExecuteAsync(
            db, d => d.MovieId != null, "movie", ImportAsync,
            (d, msg, ct) => FailAsync(d, msg, ct), logger, cancellationToken);

    public async Task ImportAsync(Download download, CancellationToken ct)
    {
        var movie = await db.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == download.MovieId, ct);
        if (movie is null)
        {
            await FailAsync(download, "Import failed: movie no longer exists", ct);
            return;
        }

        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var clientFiles = await engine.GetFilesAsync(download.InfoHash, ct);
        var videos = DownloadContents.VideoFiles(clientFiles, download.SavePath, download.Name);
        var video = MainVideoFile(videos, media.MinimumVideoFileSizeMb);
        if (video is { } main && DownloadContents.IsSplitDvdTitle(main.Path, videos.Select(v => v.Path)))
        {
            await FailAsync(download, $"Import failed: {SplitDvd}", ct, blocklist: true);
            return;
        }

        UnpackedVideos? unpacked = null;
        try
        {
            if (video is null)
            {
                // Scene releases hold the movie in a RAR set: import an unpacked copy, the torrent keeps seeding the archives.
                unpacked = await archives.UnpackDownloadAsync(clientFiles, download.SavePath, download.Name, MainArchivedVideo, ct);
                video = unpacked is null ? null : MainVideoFile(unpacked.VideoFiles, media.MinimumVideoFileSizeMb);
            }

            if (video is null)
            {
                // Fakes and empty releases: blocklist them so they are not grabbed again.
                await FailAsync(download, $"Import failed: {DownloadContents.NoVideoReason(clientFiles, download.SavePath, download.Name)}", ct, blocklist: true);
                return;
            }

            await ImportVideoAsync(download, movie, video.Value.Path, unpacked is null ? null : TransferMode.Move, media, ct);
        }
        catch (ArchiveException ex)
        {
            await FailAsync(download, $"Import failed: {ex.Message}", ct, blocklist: ex.BadRelease);
        }
        finally
        {
            unpacked?.Dispose();
        }
    }

    /// <param name="mode">How the file goes into the library; null = as the settings say.</param>
    private async Task ImportVideoAsync(Download download, Movie movie, string videoPath, TransferMode? mode, MediaManagementSettings media, CancellationToken ct)
    {
        var parsed = ReleaseParser.Parse(download.Name);
        var quality = ImportQuality(download, parsed, videoPath);

        // The headers tell the real resolution and length: a fake "2160p" is judged as what it is, and samples are refused.
        var mediaInfo = await MediaInfoReader.ReadAsync(videoPath, ct);
        var summary = MediaInfoSummary.From(mediaInfo);
        quality = MediaInfoChecks.Correct(quality, summary);
        if (MediaInfoChecks.TooShort(summary, movie.Runtime) is { } tooShort)
        {
            await FailAsync(download, $"Import failed: {tooShort}", ct, blocklist: true);
            return;
        }

        if (movie.MovieFile is { } existingFile && Qualities.FindById(existingFile.QualityId).Weight > quality.Weight)
        {
            await FailAsync(download, $"Import failed: existing file ({Qualities.FindById(existingFile.QualityId).Name}) is better", ct);
            return;
        }

        var placed = await PlaceAsync(movie, new(videoPath, quality, parsed.ReleaseGroup, download.Name, download.IndexerName, mode, mediaInfo, summary, Revision: download.Revision), media, ct);
        download.Imported = true;
        download.ImportedAt = DateTimeOffset.UtcNow;
        var entry = ImportedEntry(movie, quality, download.Name, download.IndexerName,
            $"{placed.Mode} → {placed.Destination}" + Warnings(summary, download.Name, (await settings.GetAsync<LanguageSettings>(ct)).For(movie.Languages)));
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);
        engine.MarkImported(download.InfoHash);
        await AnnounceAsync(movie, quality, placed.Upgraded, entry, ct);
    }

    /// <summary>A video to put in the library as a movie's file.</summary>
    /// <param name="Mode">How it goes there; null = as the settings say.</param>
    /// <param name="Revision">The grabbed release's (<see cref="Download.Revision"/>); the name may say a higher one.</param>
    private sealed record MovieSource(string Path, Quality Quality, string? ReleaseGroup, string SceneName, string? Indexer, TransferMode? Mode,
        MediaInfo MediaInfo, MediaInfoSummary? Summary, IReadOnlyList<string>? Languages = null, IReadOnlySet<string>? Reserved = null, int? Revision = null);

    private sealed record Placed(string Destination, TransferMode Mode, bool Upgraded);

    /// <summary>Puts the video in the movie's folder in place of the file it had, and points the movie at it (not saved yet).</summary>
    private async Task<Placed> PlaceAsync(Movie movie, MovieSource source, MediaManagementSettings media, CancellationToken ct)
    {
        var fileName = media.RenameFiles
            ? MovieNaming.BuildFileName(movie, media.MovieFileFormat, source.Quality, source.ReleaseGroup, Path.GetExtension(source.Path), source.Summary)
            : Path.GetFileName(source.Path);
        var destination = Path.Combine(movie.Path, fileName);
        LibraryPlacement.EnsureNotReserved(source.Path, destination, source.Reserved);

        // Remove the old file if we are upgrading.
        var upgraded = movie.MovieFile is not null;
        var bin = RecycleBin.From(media);
        if (movie.MovieFile is { } old)
        {
            await RemoveOldFileAsync(movie, old, bin, ct);
        }

        var mode = LibraryPlacement.Place(fileTransfer, bin, movie.Path, source.Path, destination,
            source.Mode ?? (media.UseHardlinks ? TransferMode.HardLink : TransferMode.Copy));

        var movieFile = new MovieFile
        {
            MovieId = movie.Id,
            RelativePath = Path.GetRelativePath(movie.Path, destination),
            Size = new FileInfo(destination).Length,
            QualityId = source.Quality.Id,
            ReleaseGroup = source.ReleaseGroup,
            SceneName = source.SceneName,
            Revision = Math.Max(source.Revision ?? 1, ReleaseParser.Parse(source.SceneName).Revision),
            MediaInfo = MediaInfoSummary.Serialize(source.Summary),
            EmbeddedSubtitles = EmbeddedSubtitleList.Format(EmbeddedSubtitleList.FromTracks(source.MediaInfo.Subtitles)),
        };
        if (formatCache is not null)
        {
            var profile = await db.QualityProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == movie.QualityProfileId, ct);
            LibraryFileFormats.Apply(movieFile, await formatCache.GetAsync(db.CustomFormats, ct), profile, source.SceneName, source.Indexer, source.Languages);
        }

        db.MovieFiles.Add(movieFile);
        await db.SaveChangesAsync(ct);
        movie.MovieFileId = movieFile.Id;
        logger.LogInformation("Imported {Source} to {Destination} ({Mode})", source.Path, destination, mode);
        return new Placed(destination, mode, upgraded);
    }

    private static HistoryEntry ImportedEntry(Movie movie, Quality quality, string sourceTitle, string? indexer, string message) => new()
    {
        EventType = HistoryEventType.Imported,
        SourceTitle = sourceTitle,
        MovieId = movie.Id,
        QualityId = quality.Id,
        Indexer = indexer,
        Message = message,
    };

    private async Task AnnounceAsync(Movie movie, Quality quality, bool upgraded, HistoryEntry entry, CancellationToken ct)
    {
        mediaServers.PathChanged(movie.Path);
        await eventHub.PublishAsync(EventNames.MovieUpdated, new { movie.Id }, ct);
        entry.Notice = new(Upgrade: upgraded);
        await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        push.Send(ImportedPush(movie, quality, upgraded));
    }

    /// <summary>Normalised titles of the library's movies, read once per scan of a folder or download.</summary>
    private List<(int Id, int Year, string Title, string OriginalTitle)>? _titles;

    public async Task<ManualImportMatch?> MatchAsync(ManualImportProbe file, CancellationToken ct = default)
    {
        if ((file.TitleId ?? await FindMovieAsync(file.Release, ct)) is not { } id) return null;
        var movie = await db.Movies.AsNoTracking().Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (movie is null) return null;

        var rejections = new List<string>();
        if (MediaInfoChecks.TooShort(file.MediaInfo, movie.Runtime) is { } tooShort) rejections.Add(tooShort);
        if (movie.MovieFile is { } existing && Qualities.FindById(existing.QualityId) is var current && current.Weight > file.Quality.Weight)
        {
            rejections.Add($"The existing file ({current.Name}) is better");
        }

        var wanted = (await settings.GetAsync<LanguageSettings>(ct)).For(movie.Languages);
        var warnings = new[] { MediaInfoChecks.Mislabelled(file.MediaInfo, file.Release.ReleaseTitle), MediaInfoChecks.UnwantedAudio(file.MediaInfo, wanted) };
        return new ManualImportMatch(movie.Id, movie.Title, movie.Year, [], rejections, warnings.OfType<string>().ToList());
    }

    private async Task<int?> FindMovieAsync(ParsedRelease release, CancellationToken ct)
    {
        var title = ReleaseParser.NormalizeTitle(release.Title);
        if (title.Length == 0) return null;
        _titles ??= (await db.Movies.AsNoTracking().Select(m => new { m.Id, m.Year, m.Title, m.OriginalTitle }).ToListAsync(ct))
            .Select(m => (m.Id, m.Year, ReleaseParser.NormalizeTitle(m.Title), ReleaseParser.NormalizeTitle(m.OriginalTitle))).ToList();
        var alternates = (await MovieRssSyncTask.AlternateTitleMatchesAsync(db, [title], ct)).Select(g => g.Key).ToHashSet();
        var named = _titles.Where(m => m.Title == title || m.OriginalTitle == title || alternates.Contains(m.Id)).ToList();
        // Remakes share a title: the year tells them apart, give or take one.
        // So does a date in the name, which the parser reads as an episode's air date.
        if ((release.Year ?? release.AirDate?.Year) is { } year)
        {
            named = named.Where(m => m.Year == 0 || Math.Abs(m.Year - year) <= 1).OrderBy(m => Math.Abs(m.Year - year)).ToList();
            return named.Count > 0 ? named[0].Id : null;
        }

        return named.Count == 1 ? named[0].Id : null;
    }

    public async Task<string?> CheckAsync(ManualImportChoice choice, CancellationToken ct = default) =>
        await db.Movies.AnyAsync(m => m.Id == choice.TitleId, ct) ? null : "The movie no longer exists";

    public async Task ImportAsync(ManualImportSource source, ManualImportChoice choice, CancellationToken ct = default)
    {
        var movie = await db.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == choice.TitleId, ct)
            ?? throw new InvalidOperationException("The movie no longer exists");
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var mediaInfo = await MediaInfoReader.ReadAsync(source.Path, ct);
        var placed = await PlaceAsync(movie, new(source.Path, choice.Quality, choice.ReleaseGroup, source.ReleaseName, source.Indexer, source.Mode,
            mediaInfo, MediaInfoSummary.From(mediaInfo), choice.Languages, source.Reserved), media, ct);
        var entry = ImportedEntry(movie, choice.Quality, source.ReleaseName, source.Indexer, $"Manual import: {placed.Mode} → {placed.Destination}");
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);
        await AnnounceAsync(movie, choice.Quality, placed.Upgraded, entry, ct);
    }

    /// <summary>The grabbed quality, else the release name's, else the video file name's.</summary>
    private static Quality ImportQuality(Download download, ParsedRelease parsed, string videoPath)
    {
        var quality = download.QualityId is { } qid && qid > 0 ? Qualities.FindById(qid) : parsed.Quality;
        return quality == Qualities.Unknown ? ReleaseParser.ParseQuality(Path.GetFileName(videoPath)) : quality;
    }

    private async Task RemoveOldFileAsync(Movie movie, MovieFile old, RecycleBin bin, CancellationToken ct)
    {
        // Its subtitles go with it; their rows cascade with the MovieFile.
        bin.RemoveVideo(movie.Path, Path.Combine(movie.Path, old.RelativePath));

        movie.MovieFileId = null;
        db.MovieFiles.Remove(old);
        await db.SaveChangesAsync(ct);
    }

    private static PushMessage ImportedPush(Movie movie, Quality quality, bool upgraded) =>
        new(PushKind.Imported, movie.Year > 0 ? $"{movie.Title} ({movie.Year})" : movie.Title,
            upgraded ? $"Upgraded to {quality.Name}" : $"Downloaded in {quality.Name}", $"/movies/{movie.Id}", $"movie-{movie.Id}",
            MovieId: movie.Id);

    /// <summary>Media info warnings worth keeping in the history entry (mislabelled resolution, unwanted audio).</summary>
    private static string Warnings(MediaInfoSummary? summary, string releaseName, IReadOnlyList<string> wantedLanguages)
    {
        var warnings = new[] { MediaInfoChecks.Mislabelled(summary, releaseName), MediaInfoChecks.UnwantedAudio(summary, wantedLanguages) }
            .OfType<string>().ToList();
        return warnings.Count > 0 ? " · " + string.Join("; ", warnings) : string.Empty;
    }

    private const string SplitDvd = "the movie is split over several DVD files (VOB), which can't be imported as one";

    /// <exception cref="ArchiveException">The movie is a DVD split over several files.</exception>
    private static IEnumerable<ArchivedVideo> MainArchivedVideo(IReadOnlyList<ArchivedVideo> videos) =>
        DownloadContents.IsSplitDvdTitle(videos[0].Entry, videos.Select(v => v.Entry))
            ? throw new ArchiveException(SplitDvd, badRelease: true)
            : videos.Take(1);

    private static (string Path, long Length)? MainVideoFile(IReadOnlyList<(string Path, long Length)> candidates, int minSizeMb)
    {
        // Prefer files above the minimum size; fall back to the largest video if all are small.
        var big = candidates.FirstOrDefault(f => f.Length >= (long)minSizeMb * 1024 * 1024);
        if (big != default) return big;
        return candidates.Count > 0 ? candidates[0] : null;
    }

    /// <param name="blocklist">The release itself is bad (not the library's state): blocklist it and, when enabled, search for another.</param>
    private async Task FailAsync(Download download, string message, CancellationToken ct, bool blocklist = false)
    {
        download.ImportMessage = message;
        var entry = new HistoryEntry
        {
            EventType = HistoryEventType.DownloadFailed,
            SourceTitle = download.Name,
            MovieId = download.MovieId,
            QualityId = download.QualityId,
            Indexer = download.IndexerName,
            Message = message,
        };
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);
        logger.LogWarning("{Message} ({Name})", message, download.Name);
        await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        push.Send(new PushMessage(PushKind.ImportFailed, download.Name, message, "/activity", $"failed-{download.Id}", MovieId: download.MovieId));
        if (blocklist && failedDownloads is not null)
        {
            await failedDownloads.BlocklistAsync(download, message, ct: ct);
        }
    }
}
