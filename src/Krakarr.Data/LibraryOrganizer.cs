using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Http;
using Krakarr.Core.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Data;

/// <summary>Titles to organize together, e.g. a selection of a list or a whole library.</summary>
public sealed record BulkOrganizeRequest(IReadOnlyList<int> Ids, bool RenameFolder = false);

/// <summary>A file that would get another path inside its title's folder.</summary>
public sealed record BulkOrganizeFile(string Existing, string New);

/// <summary>What organizing one title of several would change: its folder, files or both.</summary>
/// <param name="Files">The first <see cref="LibraryOrganizer.MaxPreviewFiles"/> files that would be renamed.</param>
/// <param name="FileCount">All files that would be renamed.</param>
public sealed record BulkOrganizeItem(int Id, string Title, int Year, string Path, string? NewPath, IReadOnlyList<BulkOrganizeFile> Files, int FileCount);

/// <summary>What organizing several titles would change.</summary>
/// <param name="Checked">Titles looked at.</param>
/// <param name="Titles">Titles whose folder or files would be renamed.</param>
/// <param name="TitlesWithFiles">Those with files to rename: what is left when folders are kept.</param>
/// <param name="Folders">Folders that would be renamed.</param>
/// <param name="Files">Files that would be renamed.</param>
/// <param name="Items">The first <see cref="LibraryOrganizer.MaxPreviewItems"/> titles with files to rename, and as many with only a folder.</param>
public sealed record BulkOrganizePreview(int Checked, int Titles, int TitlesWithFiles, int Folders, int Files, IReadOnlyList<BulkOrganizeItem> Items);

/// <summary>How organizing several titles went.</summary>
/// <param name="ItemLabel">What the summary calls the titles, e.g. "movie(s)".</param>
/// <param name="Organized">Titles whose folder or files were renamed.</param>
/// <param name="Problems">Why folders or files were skipped.</param>
/// <param name="Cancelled">It was stopped before every title was looked at.</param>
public sealed record BulkOrganizeResult(string ItemLabel, int Organized, IReadOnlyList<string> Problems, bool Cancelled)
{
    public string Summary => BulkLimits.Summary(Organized == 0 && Problems.Count == 0 ? "Already organized" : $"Organized {Organized} {ItemLabel}", Problems);
}

/// <summary>What organizing one title did and what it had to skip.</summary>
/// <param name="Done">What was renamed, for the command log.</param>
/// <param name="Moves">The history entries of the moves, one each.</param>
public sealed record OrganizeOutcome(string Title, List<string> Done, List<HistoryEntry> Moves, List<string> Problems)
{
    public OrganizeOutcome(string title) : this(title, [], [], []) { }

    public string Summary
    {
        get
        {
            var result = (Done.Count, Problems.Count) switch
            {
                (0, 0) => "already organized",
                (0, _) => "nothing renamed",
                _ => string.Join(", ", Done),
            };
            var skipped = Problems.Count > 0 ? $" · skipped: {string.Join("; ", Problems)}" : string.Empty;
            return $"{Title}: {result}{skipped}";
        }
    }
}

/// <summary>Titles planned together by <see cref="LibraryOrganizer.PlanManyAsync"/>.</summary>
/// <param name="Requested">Ids in the batch.</param>
/// <param name="Found">Those that (still) exist.</param>
/// <param name="Changes">Titles with something to rename.</param>
public sealed record OrganizeBatch(int Requested, int Found, IReadOnlyList<BulkOrganizeItem> Changes);

/// <summary>
/// Renames titles to the configured naming formats, one or many at a time. Movies and series each plan and apply their own
/// renames; going through a selection, reporting and recording are shared here.
/// </summary>
public abstract class LibraryOrganizer(KrakarrDbContext db, IEventHub eventHub, ILogger logger)
{
    /// <summary>Most titles of one kind a preview of several lists; the rest is only counted.</summary>
    public const int MaxPreviewItems = 100;

    /// <summary>Most files a preview of several titles lists per title.</summary>
    public const int MaxPreviewFiles = 10;

    /// <summary>What summaries call the titles, e.g. "movie(s)".</summary>
    protected abstract string ItemLabel { get; }

    /// <summary>Plans titles in batches, so a large library is never in memory at once.</summary>
    protected abstract IAsyncEnumerable<OrganizeBatch> PlanManyAsync(IReadOnlyList<int> ids, CancellationToken ct);

    /// <summary>Renames one title. Not cancellable: a file moved on disk must have its new path saved.</summary>
    /// <exception cref="KeyNotFoundException">There is no such title.</exception>
    protected abstract Task<OrganizeOutcome> ApplyAsync(int id, bool renameFolder);

    /// <summary>Applies the plan of one title and returns a one-line summary for the command log.</summary>
    public async Task<string> OrganizeAsync(int id, bool renameFolder, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var outcome = await ApplyAsync(id, renameFolder);
        // One event is enough for an open page to load the new entries.
        if (outcome.Moves.Count > 0) await eventHub.PublishAsync(EventNames.HistoryAdded, outcome.Moves[^1], CancellationToken.None);
        return outcome.Summary;
    }

    /// <summary>
    /// Organizes a title that was just imported, its folder included. Never throws: the import itself succeeded, so a failed
    /// rename is only reported.
    /// </summary>
    public async Task<string> OrganizeImportedAsync(int id)
    {
        db.ChangeTracker.Clear();
        try
        {
            return await OrganizeAsync(id, renameFolder: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not rename imported title {Id}", id);
            return $"could not rename: {PublicError.Describe(ex)}";
        }
    }

    /// <summary>What organizing the titles <paramref name="ids"/> (in this order) would change.</summary>
    public async Task<BulkOrganizePreview> PreviewManyAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        var (looked, titles, withFiles, folders, files) = (0, 0, 0, 0, 0);
        var items = new List<BulkOrganizeItem>();
        await foreach (var batch in PlanManyAsync(ids, ct))
        {
            looked += batch.Found;
            foreach (var item in batch.Changes)
            {
                titles++;
                files += item.FileCount;
                if (item.NewPath is not null) folders++;
                if (item.FileCount > 0) withFiles++;
                // Folder-only changes have a limit of their own, so they never crowd out the files when folders are left alone.
                if ((item.FileCount > 0 ? withFiles : titles - withFiles) <= MaxPreviewItems) items.Add(item);
            }
        }

        return new BulkOrganizePreview(looked, titles, withFiles, folders, files, items);
    }

    /// <summary>
    /// Organizes the titles <paramref name="ids"/> one by one; those that already match are left alone. Tripping
    /// <paramref name="ct"/> stops between two titles, never halfway one, and still returns what was done.
    /// </summary>
    /// <param name="progress">Called with the number of titles looked at so far.</param>
    public async Task<BulkOrganizeResult> OrganizeManyAsync(IReadOnlyList<int> ids, bool renameFolder, Action<int>? progress = null, CancellationToken ct = default)
    {
        var (looked, organized) = (0, 0);
        var problems = new List<string>();
        try
        {
            await foreach (var batch in PlanManyAsync(ids, ct))
            {
                var changes = batch.Changes.Where(i => i.FileCount > 0 || renameFolder).ToList();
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
            return new BulkOrganizeResult(ItemLabel, organized, problems, Cancelled: true);
        }

        return new BulkOrganizeResult(ItemLabel, organized, problems, Cancelled: false);
    }

    /// <summary>Organizes one title of several, adding what went wrong to <paramref name="problems"/>. True when anything was renamed.</summary>
    private async Task<bool> TryApplyAsync(BulkOrganizeItem item, bool renameFolder, List<string> problems)
    {
        db.ChangeTracker.Clear();
        try
        {
            var outcome = await ApplyAsync(item.Id, renameFolder);
            foreach (var problem in outcome.Problems)
            {
                // The summary only names the first few.
                logger.LogWarning("Could not organize {Title}: {Problem}", item.Title, problem);
                problems.Add($"{item.Title}: {problem}");
            }

            return outcome.Moves.Count > 0;
        }
        catch (KeyNotFoundException)
        {
            return false; // Deleted since it was planned.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not organize {Title}", item.Title);
            problems.Add($"{item.Title}: {PublicError.Describe(ex)}");
            return false;
        }
    }

    /// <summary>Adds a move to the title's history (saved with the new path) and to <paramref name="outcome"/>.</summary>
    protected void Record(OrganizeOutcome outcome, HistoryEntry entry)
    {
        db.History.Add(entry);
        outcome.Moves.Add(entry);
    }

    /// <summary>History entry of a file moved inside its title's folder; both paths are relative to it.</summary>
    protected static HistoryEntry FileMove(string from, string to) =>
        new() { EventType = HistoryEventType.Renamed, SourceTitle = to, Message = $"Renamed from {from}" };

    /// <summary>History entry of a renamed title folder. Only names it: where the library is stored isn't for everyone.</summary>
    protected static HistoryEntry FolderMove(string from, string to) =>
        new() { EventType = HistoryEventType.Renamed, SourceTitle = FolderName(to), Message = $"Folder renamed from {FolderName(from)}" };

    private static string FolderName(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path));

    /// <summary>Queues <see cref="OrganizeManyAsync"/> as a background task its starter can follow and cancel.</summary>
    public static CommandInfo Enqueue<TOrganizer>(ICommandQueue commands, BackgroundTasks tasks, string label, IReadOnlyList<int> ids, bool renameFolder, int? ownerId)
        where TOrganizer : LibraryOrganizer
    {
        var taskId = $"organize.{Guid.NewGuid():N}";
        var cancel = tasks.Queue(taskId, "organize", $"Organize {label}", link: null, ownerId);
        return commands.Enqueue($"Organize: {label}", async (sp, token) =>
        {
            if (cancel.IsCancellationRequested) return BackgroundTasks.CancelledMessage; // cancelled while queued
            tasks.Stage(taskId, "Renaming files…");
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, cancel);
                var organizer = sp.GetRequiredService<TOrganizer>();
                var result = await organizer.OrganizeManyAsync(ids, renameFolder, looked => tasks.Report(taskId, 100.0 * looked / ids.Count), stop.Token);
                var message = result.Cancelled ? $"{BackgroundTasks.CancelledMessage}: {result.Summary}" : result.Summary;
                tasks.Complete(taskId, success: result.Organized > 0 || result.Problems.Count == 0, message, result.Cancelled);
                return message;
            }
            catch (Exception ex)
            {
                tasks.Complete(taskId, success: false, ex.Message);
                throw;
            }
        });
    }
}
