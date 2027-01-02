using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Krakarr.Core.Jobs;
using Krakarr.Core.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Data;

/// <summary>How <see cref="LibraryBulkOperations.RefreshManyAsync"/> loads and refreshes one kind of library item.</summary>
/// <param name="RescanDisk">Used instead of <paramref name="Refresh"/> once the metadata service looks down.</param>
/// <param name="ItemLabel">What the summary calls the items, e.g. "movie(s)".</param>
/// <param name="AfterAll">Runs once after the last item.</param>
public sealed record BulkRefresh<TItem>(
    Func<IServiceProvider, KrakarrDbContext, int, CancellationToken, Task<TItem?>> LoadItem,
    Func<IServiceProvider, TItem, CancellationToken, Task> Refresh,
    Func<IServiceProvider, TItem, CancellationToken, Task> RescanDisk,
    string ItemLabel,
    Func<KrakarrDbContext, CancellationToken, Task>? AfterAll = null) where TItem : class, ILibraryItem;

/// <summary>Shared bulk edit/search/refresh/delete workflows for movies and series.</summary>
public static class LibraryBulkOperations
{
    /// <summary>Validates a bulk edit request and returns the cleaned ids or a problem message.</summary>
    public static async Task<(IReadOnlyList<int>? Ids, string? Error)> ValidateBulkEditAsync(
        KrakarrDbContext db, BulkEditRequest req, MediaType mediaType, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } ids) return (null, BulkLimits.InvalidMessage);
        if (req.Monitored is null && req.QualityProfileId is null && req.LibraryId is null)
            return (null, "Nothing to change");
        if (req.LibraryId is { } targetLibrary && !await db.LibraryHoldsAsync(targetLibrary, mediaType, ct))
            return (null, "Library does not exist");
        if (req.QualityProfileId is { } profileId && !await db.QualityProfiles.AnyAsync(p => p.Id == profileId, ct))
            return (null, "Quality profile does not exist");
        return (ids, null);
    }

    /// <summary>Enqueues a bulk search command that clears the change tracker between items.</summary>
    public static CommandInfo EnqueueBulkSearch(
        ICommandQueue commands,
        string commandName,
        IReadOnlyList<int> ids,
        Func<IServiceProvider, int, CancellationToken, Task<bool>> searchAndCheckGrabbed,
        Func<int, int, string> formatSummary) =>
        commands.Enqueue(commandName, async (sp, token) =>
        {
            var scopedDb = sp.GetRequiredService<KrakarrDbContext>();
            var (searched, grabbed, failures) = (0, 0, new List<string>());
            foreach (var id in ids)
            {
                scopedDb.ChangeTracker.Clear();
                try
                {
                    if (await searchAndCheckGrabbed(sp, id, token)) grabbed++;
                    searched++;
                }
                catch (KeyNotFoundException)
                {
                    // Deleted since the command was queued.
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add(PublicError.Describe(ex));
                }
            }

            return BulkLimits.Summary(formatSummary(searched, grabbed), failures);
        });

    /// <summary>Refreshes a list of library items with a metadata circuit-breaker that falls back to disk rescans.</summary>
    public static async Task<string?> RefreshManyAsync<TItem>(
        IServiceProvider sp, IReadOnlyList<int> ids, BulkRefresh<TItem> operation, CancellationToken token) where TItem : class, ILibraryItem
    {
        var scopedDb = sp.GetRequiredService<KrakarrDbContext>();
        var (refreshed, failures, skipMetadata) = (0, new List<string>(), false);
        foreach (var id in ids)
        {
            scopedDb.ChangeTracker.Clear();
            var item = await operation.LoadItem(sp, scopedDb, id, token);
            if (item is null) continue;
            if (skipMetadata)
            {
                await operation.RescanDisk(sp, item, token);
                continue;
            }

            try
            {
                await operation.Refresh(sp, item, token);
                refreshed++;
            }
            catch (MetadataException ex)
            {
                failures.Add($"{item.Title}: {ex.Message}");
                if (failures.Count >= 3 && refreshed == 0) skipMetadata = true;
            }
        }

        if (operation.AfterAll is { } afterAll) await afterAll(scopedDb, token);
        return BulkLimits.Summary($"Refreshed {refreshed} {operation.ItemLabel}", failures);
    }

    /// <summary>Deletes each item one at a time, clearing the change tracker between items.</summary>
    public static async Task<BulkResult> DeleteManyAsync<TItem>(
        KrakarrDbContext db,
        IReadOnlyList<int> ids,
        Func<int, CancellationToken, Task<TItem?>> loadItem,
        Func<TItem, CancellationToken, Task<string?>> deleteItem,
        CancellationToken ct,
        Func<CancellationToken, Task>? afterAll = null) where TItem : class, ILibraryItem
    {
        var (deleted, errors) = (0, new List<string>());
        foreach (var id in ids)
        {
            db.ChangeTracker.Clear();
            var item = await loadItem(id, ct);
            if (item is null) continue;
            try
            {
                if (await deleteItem(item, ct) is { } error) errors.Add(error);
                else deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{item.Title}: {PublicError.Describe(ex)}");
            }
        }

        if (afterAll is not null) await afterAll(ct);
        return new BulkResult(deleted, errors);
    }
}
