using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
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
{
    public async Task<MovieOrganizePreview?> PreviewAsync(int movieId, CancellationToken ct = default)
    {
        var movie = await db.Movies.AsNoTracking().Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == movieId, ct);
        if (movie is null) return null;
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        return new MovieOrganizePreview(movie.Path, await FolderTargetAsync(movie, media, ct), Plan(movie, media) is { } item ? [item] : []);
    }

    /// <summary>Applies the plan and returns a one-line summary for the command log.</summary>
    public async Task<string> OrganizeAsync(int movieId, bool renameFolder, CancellationToken ct = default)
    {
        var movie = await db.Movies.Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == movieId, ct)
            ?? throw new KeyNotFoundException($"Movie {movieId} not found");
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var subtitles = movie.MovieFile is { Id: var fileId }
            ? await db.SubtitleFiles.Where(s => s.MovieFileId == fileId).ToListAsync(ct)
            : [];
        var done = new List<string>();
        var problems = new List<string>();

        if (renameFolder && await FolderTargetAsync(movie, media, ct) is { } target)
        {
            if (await MoveFolderAsync(movie, target, subtitles, ct) is { } problem) problems.Add(problem);
            else done.Add($"moved folder to {target}");
        }

        if (Plan(movie, media) is { } item)
        {
            if (Rename(movie, item, subtitles) is { } problem)
            {
                problems.Add($"{item.Existing}: {problem}");
            }
            else
            {
                await db.SaveChangesAsync(ct);
                LibraryFiles.DeleteEmptyFolders(movie.Path, Path.GetDirectoryName(Path.Combine(movie.Path, item.Existing))!);
                mediaServers.PathChanged(movie.Path);
                done.Add($"renamed file to {item.New}");
            }
        }

        await eventHub.PublishAsync(EventNames.MovieUpdated, new { movie.Id }, ct);

        return Summary(movie, done, problems);
    }

    private static string Summary(Movie movie, List<string> done, List<string> problems)
    {
        if (done.Count == 0) done.Add(problems.Count == 0 ? "already organized" : "nothing renamed");
        var skipped = problems.Count > 0 ? $" · skipped: {string.Join("; ", problems)}" : string.Empty;
        return $"{movie.Title}: {string.Join(", ", done)}{skipped}";
    }

    /// <summary>Moves the movie folder and saves its new path. Returns why it could not, or null when it did.</summary>
    private async Task<string?> MoveFolderAsync(Movie movie, string target, List<SubtitleFile> subtitles, CancellationToken ct)
    {
        // A movie without a file may not have its folder on disk yet, so the database has to be asked as well.
        if (await db.Movies.AnyAsync(m => m.Id != movie.Id && m.Path == target, ct)) return $"another movie already uses {target}";

        var oldFolder = movie.Path;
        if (ItemOrganizer.MoveFolder(oldFolder, target, subtitles) is { } problem) return problem;

        movie.Path = target;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Moved movie folder {Source} to {Destination}", oldFolder, target);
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
            return ex.Message;
        }

        movie.MovieFile!.RelativePath = item.New;
        logger.LogInformation("Organized {Source} to {Destination}", source, destination);
        return null;
    }

    private async Task<string?> FolderTargetAsync(Movie movie, MediaManagementSettings media, CancellationToken ct)
    {
        var roots = await db.RootFolders.AsNoTracking().Where(r => r.MediaType == MediaType.Movie).Select(r => r.Path).ToListAsync(ct);
        return ItemOrganizer.FolderTarget(roots, movie.Path, () => MovieNaming.BuildFolderName(movie, media.MovieFolderFormat));
    }
}
