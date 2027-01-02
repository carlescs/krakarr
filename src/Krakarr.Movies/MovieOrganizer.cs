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

/// <summary>Movies to organize together, e.g. a selection of the movie list or a whole library.</summary>
public sealed record BulkMovieOrganizeRequest(IReadOnlyList<int> Ids, bool RenameFolder = false);

/// <summary>What organizing one movie of several would change: its folder, its file or both.</summary>
public sealed record BulkMovieOrganizeItem(int Id, string Title, int Year, string Path, string? NewPath, MovieOrganizeItem? File);

/// <summary>What organizing several movies would change.</summary>
/// <param name="Checked">Movies looked at.</param>
/// <param name="Movies">Movies whose folder or file would be renamed.</param>
/// <param name="Folders">Folders that would be renamed.</param>
/// <param name="Files">Files that would be renamed.</param>
/// <param name="Items">The first <see cref="MovieOrganizer.MaxPreviewItems"/> changes to files, and as many to folders alone.</param>
public sealed record BulkMovieOrganizePreview(int Checked, int Movies, int Folders, int Files, IReadOnlyList<BulkMovieOrganizeItem> Items);

/// <summary>How organizing several movies went.</summary>
/// <param name="Organized">Movies whose folder or file was renamed.</param>
/// <param name="Problems">Why a folder or file was skipped.</param>
/// <param name="Cancelled">It was stopped before every movie was looked at.</param>
public sealed record BulkMovieOrganizeResult(int Organized, IReadOnlyList<string> Problems, bool Cancelled)
{
    public string Summary => BulkLimits.Summary(Organized == 0 && Problems.Count == 0 ? "Already organized" : $"Organized {Organized} movie(s)", Problems);
}

/// <summary>
/// Renames the file of a movie so it follows the configured naming format and sits directly in the movie folder and,
/// optionally, renames that folder. Subtitle files next to the video are renamed with it.
/// </summary>
public sealed class MovieOrganizer(KrakarrDbContext db, ISettingsService settings, IEventHub eventHub, IMediaServerNotifier mediaServers, ILogger<MovieOrganizer> logger)
{
    /// <summary>Most changes of one kind a preview of several movies lists; the rest is only counted.</summary>
    public const int MaxPreviewItems = 100;

    /// <summary>Movies planned per query when organizing several.</summary>
    private const int BatchSize = 200;

    /// <summary>What <see cref="ApplyAsync"/> did and what it had to skip; <see cref="Changed"/> when anything was renamed.</summary>
    private sealed record Outcome(string Title, List<string> Done, List<string> Problems)
    {
        public bool Changed => Done.Count > 0;
    }

    public async Task<MovieOrganizePreview?> PreviewAsync(int movieId, CancellationToken ct = default)
    {
        var movie = await db.Movies.AsNoTracking().Include(m => m.MovieFile).FirstOrDefaultAsync(m => m.Id == movieId, ct);
        if (movie is null) return null;
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        return new MovieOrganizePreview(movie.Path, await FolderTargetAsync(movie, media, ct), Plan(movie, media) is { } item ? [item] : []);
    }

    /// <summary>What organizing the movies <paramref name="ids"/> (in this order) would change.</summary>
    public async Task<BulkMovieOrganizePreview> PreviewManyAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        var (looked, movies, folders, files) = (0, 0, 0, 0);
        var items = new List<BulkMovieOrganizeItem>();
        await foreach (var batch in PlanManyAsync(ids, ct))
        {
            looked += batch.Found;
            foreach (var item in batch.Changes)
            {
                movies++;
                if (item.NewPath is not null) folders++;
                if (item.File is not null) files++;
                // Folder-only changes have a limit of their own, so they never crowd out the files when folders are left alone.
                if ((item.File is not null ? files : movies - files) <= MaxPreviewItems) items.Add(item);
            }
        }

        return new BulkMovieOrganizePreview(looked, movies, folders, files, items);
    }

    /// <summary>
    /// Organizes the movies <paramref name="ids"/> one by one; those that already match are left alone. Tripping
    /// <paramref name="ct"/> stops between two movies, never halfway one, and still returns what was done.
    /// </summary>
    /// <param name="progress">Called with the number of movies looked at so far.</param>
    public async Task<BulkMovieOrganizeResult> OrganizeManyAsync(IReadOnlyList<int> ids, bool renameFolder, Action<int>? progress = null, CancellationToken ct = default)
    {
        var (looked, organized) = (0, 0);
        var problems = new List<string>();
        try
        {
            await foreach (var batch in PlanManyAsync(ids, ct))
            {
                var changes = batch.Changes.Where(i => i.File is not null || renameFolder).ToList();
                for (var i = 0; i < changes.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await TryApplyAsync(changes[i], renameFolder, problems)) organized++;
                    progress?.Invoke(looked + batch.Requested * (i + 1) / changes.Count);
                }

                looked += batch.Requested;
                progress?.Invoke(looked);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new BulkMovieOrganizeResult(organized, problems, Cancelled: true);
        }

        return new BulkMovieOrganizeResult(organized, problems, Cancelled: false);
    }

    /// <summary>Organizes one movie of several, adding what went wrong to <paramref name="problems"/>. True when anything was renamed.</summary>
    private async Task<bool> TryApplyAsync(BulkMovieOrganizeItem item, bool renameFolder, List<string> problems)
    {
        db.ChangeTracker.Clear();
        try
        {
            // Not cancellable: a file moved on disk must have its new path saved.
            var outcome = await ApplyAsync(item.Id, renameFolder, CancellationToken.None);
            foreach (var problem in outcome.Problems)
            {
                // The summary only names the first few.
                logger.LogWarning("Could not organize {Movie}: {Problem}", item.Title, problem);
                problems.Add($"{item.Title}: {problem}");
            }

            return outcome.Changed;
        }
        catch (KeyNotFoundException)
        {
            return false; // Deleted since it was planned.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not organize {Movie}", item.Title);
            problems.Add($"{item.Title}: {PublicError.Describe(ex)}");
            return false;
        }
    }

    /// <param name="Requested">Ids in the batch.</param>
    /// <param name="Found">Those that (still) exist.</param>
    private sealed record PlanBatch(int Requested, int Found, List<BulkMovieOrganizeItem> Changes);

    /// <summary>Plans the movies in batches, so a large library is never in memory at once.</summary>
    private async IAsyncEnumerable<PlanBatch> PlanManyAsync(IReadOnlyList<int> ids, [EnumeratorCancellation] CancellationToken ct)
    {
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var roots = await RootsAsync(ct);
        foreach (var batch in ids.Chunk(BatchSize))
        {
            var movies = await db.Movies.AsNoTracking().Include(m => m.MovieFile).Where(m => batch.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
            var changes = new List<BulkMovieOrganizeItem>();
            foreach (var id in batch)
            {
                if (!movies.TryGetValue(id, out var movie)) continue;
                var (folder, file) = (FolderTarget(roots, movie, media), Plan(movie, media));
                if (folder is not null || file is not null) changes.Add(new BulkMovieOrganizeItem(id, movie.Title, movie.Year, movie.Path, folder, file));
            }

            yield return new PlanBatch(batch.Length, movies.Count, changes);
        }
    }

    /// <summary>Applies the plan and returns a one-line summary for the command log.</summary>
    public async Task<string> OrganizeAsync(int movieId, bool renameFolder, CancellationToken ct = default) =>
        Summary(await ApplyAsync(movieId, renameFolder, ct));

    private async Task<Outcome> ApplyAsync(int movieId, bool renameFolder, CancellationToken ct)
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

        return new Outcome(movie.Title, done, problems);
    }

    private static string Summary(Outcome outcome)
    {
        var (title, done, problems) = outcome;
        var result = (done.Count, problems.Count) switch
        {
            (0, 0) => "already organized",
            (0, _) => "nothing renamed",
            _ => string.Join(", ", done),
        };
        var skipped = problems.Count > 0 ? $" · skipped: {string.Join("; ", problems)}" : string.Empty;
        return $"{title}: {result}{skipped}";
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
            return PublicError.Describe(ex);
        }

        movie.MovieFile!.RelativePath = item.New;
        logger.LogInformation("Organized {Source} to {Destination}", source, destination);
        return null;
    }

    private async Task<string?> FolderTargetAsync(Movie movie, MediaManagementSettings media, CancellationToken ct) =>
        FolderTarget(await RootsAsync(ct), movie, media);

    private static string? FolderTarget(List<string> roots, Movie movie, MediaManagementSettings media) =>
        ItemOrganizer.FolderTarget(roots, movie.Path, () => MovieNaming.BuildFolderName(movie, media.MovieFolderFormat));

    private Task<List<string>> RootsAsync(CancellationToken ct) =>
        db.RootFolders.AsNoTracking().Where(r => r.MediaType == MediaType.Movie).Select(r => r.Path).ToListAsync(ct);
}
