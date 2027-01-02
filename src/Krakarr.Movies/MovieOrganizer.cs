using System.Runtime.CompilerServices;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Http;
using Krakarr.Core.MediaServers;
using Krakarr.Data;
using Krakarr.Media.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Movies;

/// <summary>A movie file whose path differs from what the naming settings produce.</summary>
public sealed record MovieOrganizeItem(int MovieFileId, string Existing, string New, string? Problem = null);

/// <summary>
/// What organizing a movie would change. <see cref="NewPath"/> is null when the movie folder already matches (or cannot be
/// renamed); <see cref="Files"/> holds the movie's file, or nothing when it already matches.
/// </summary>
public sealed record MovieOrganizePreview(string Path, string? NewPath, IReadOnlyList<MovieOrganizeItem> Files);

public sealed record MovieOrganizeRequest(bool RenameFolder);

/// <summary>
/// Renames the file of a movie so it follows the configured naming format and sits directly in the movie folder and,
/// optionally, renames that folder. Subtitle files next to the video are renamed with it.
/// </summary>
public sealed class MovieOrganizer(KrakarrDbContext db, ISettingsService settings, IEventHub eventHub, IMediaServerNotifier mediaServers, ILogger<MovieOrganizer> logger)
    : LibraryOrganizer(db, eventHub, logger)
{
    /// <summary>Movies planned per query when organizing several.</summary>
    private const int BatchSize = 200;

    private readonly KrakarrDbContext _db = db;
    private readonly IEventHub _eventHub = eventHub;
    private readonly ILogger<MovieOrganizer> _logger = logger;

    protected override string ItemLabel => "movie(s)";

    public async Task<MovieOrganizePreview?> PreviewAsync(int movieId, CancellationToken ct = default)
    {
        var movie = await _db.Movies.AsNoTracking().Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == movieId, ct);
        if (movie is null) return null;
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        return new MovieOrganizePreview(movie.Path, await FolderTargetAsync(movie, media, ct), Plan(movie, media) is { } item ? [item] : []);
    }

    protected override async IAsyncEnumerable<OrganizeBatch> PlanManyAsync(IReadOnlyList<int> ids, [EnumeratorCancellation] CancellationToken ct)
    {
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var roots = await RootsAsync(ct);
        foreach (var batch in ids.Chunk(BatchSize))
        {
            var movies = await _db.Movies.AsNoTracking().Include(m => m.MovieFile).Where(m => batch.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
            var changes = new List<BulkOrganizeItem>();
            foreach (var id in batch)
            {
                if (!movies.TryGetValue(id, out var movie)) continue;
                List<BulkOrganizeFile> files = Plan(movie, media) is { } file ? [new(file.Existing, file.New)] : [];
                var folder = FolderTarget(roots, movie, media);
                if (folder is not null || files.Count > 0) changes.Add(new BulkOrganizeItem(id, movie.Title, movie.Year, movie.Path, folder, files, files.Count));
            }

            yield return new OrganizeBatch(batch.Length, movies.Count, changes);
        }
    }

    protected override async Task<OrganizeOutcome> ApplyAsync(int id, bool renameFolder)
    {
        var ct = CancellationToken.None;
        var movie = await _db.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == id, ct)
            ?? throw new KeyNotFoundException($"Movie {id} not found");
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var subtitles = movie.MovieFile is { Id: var fileId }
            ? await _db.SubtitleFiles.Where(s => s.MovieFileId == fileId).ToListAsync(ct)
            : [];
        var outcome = new OrganizeOutcome(movie.Title);

        if (renameFolder && await FolderTargetAsync(movie, media, ct) is { } target)
        {
            if (await MoveFolderAsync(movie, target, subtitles, outcome) is { } problem) outcome.Problems.Add(problem);
            else outcome.Done.Add($"moved folder to {target}");
        }

        if (Plan(movie, media) is { } item)
        {
            if (Rename(movie, item, subtitles) is { } problem)
            {
                outcome.Problems.Add($"{item.Existing}: {problem}");
            }
            else
            {
                Record(outcome, movie, FileMove(item.Existing, item.New));
                await _db.SaveChangesAsync(ct);
                LibraryFiles.DeleteEmptyFolders(movie.Path, Path.GetDirectoryName(Path.Combine(movie.Path, item.Existing))!);
                mediaServers.PathChanged(movie.Path);
                outcome.Done.Add($"renamed file to {item.New}");
            }
        }

        await _eventHub.PublishAsync(EventNames.MovieUpdated, new { movie.Id }, ct);
        return outcome;
    }

    private void Record(OrganizeOutcome outcome, Movie movie, HistoryEntry entry)
    {
        entry.MovieId = movie.Id;
        Record(outcome, entry);
    }

    /// <summary>Moves the movie folder and saves its new path. Returns why it could not, or null when it did.</summary>
    private async Task<string?> MoveFolderAsync(Movie movie, string target, List<SubtitleFile> subtitles, OrganizeOutcome outcome)
    {
        var ct = CancellationToken.None;
        // A movie without a file may not have its folder on disk yet, so the database has to be asked as well.
        if (await _db.Movies.AnyAsync(m => m.Id != movie.Id && m.Path == target, ct)) return $"another movie already uses {target}";

        var oldFolder = movie.Path;
        if (ItemOrganizer.MoveFolder(oldFolder, target, subtitles) is { } problem) return problem;

        movie.Path = target;
        Record(outcome, movie, FolderMove(oldFolder, target));
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Moved movie folder {Source} to {Destination}", oldFolder, target);
        mediaServers.PathChanged(oldFolder);
        mediaServers.PathChanged(target);
        return null;
    }

    /// <summary>The rename the movie's file needs, or null when it has none or already matches. Pure; unit tested.</summary>
    public static MovieOrganizeItem? Plan(Movie movie, MediaManagementSettings media)
    {
        if (movie.MovieFile is not { } file) return null;
        var expected = media.RenameFiles
            ? MovieNaming.BuildFileName(movie, media.MovieFileFormat, Qualities.FindById(file.QualityId), file.ReleaseGroup,
                Path.GetExtension(file.RelativePath), MediaInfoSummary.Parse(file.MediaInfo))
            : Path.GetFileName(file.RelativePath);
        return string.Equals(expected, file.RelativePath, StringComparison.Ordinal) ? null : new MovieOrganizeItem(file.Id, file.RelativePath, expected);
    }

    /// <summary>Moves the file (and its subtitles) to its planned name. Returns why it could not, or null when it did.</summary>
    private string? Rename(Movie movie, MovieOrganizeItem item, List<SubtitleFile> subtitles)
    {
        var source = Path.Combine(movie.Path, item.Existing);
        var destination = Path.Combine(movie.Path, item.New);
        if (!File.Exists(source)) return "file not found";
        if (File.Exists(destination) && !string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)) return $"{item.New} already exists";

        try
        {
            ItemOrganizer.MoveVideo(source, destination, subtitles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PublicError.Describe(ex);
        }

        movie.MovieFile!.RelativePath = item.New;
        _logger.LogInformation("Organized {Source} to {Destination}", source, destination);
        return null;
    }

    private async Task<string?> FolderTargetAsync(Movie movie, MediaManagementSettings media, CancellationToken ct) =>
        FolderTarget(await RootsAsync(ct), movie, media);

    private static string? FolderTarget(List<string> roots, Movie movie, MediaManagementSettings media) =>
        ItemOrganizer.FolderTarget(roots, movie.Path, () => MovieNaming.BuildFolderName(movie, media.MovieFolderFormat));

    private Task<List<string>> RootsAsync(CancellationToken ct) =>
        _db.RootFolders.AsNoTracking().Where(r => r.MediaType == MediaType.Movie).Select(r => r.Path).ToListAsync(ct);
}
