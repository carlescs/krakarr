using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Downloads;

/// <summary>One blocklisted release, with the title of its movie or series.</summary>
public sealed record BlocklistItem(
    int Id, string SourceTitle, int? MovieId, int? SeriesId, string? MediaTitle, IReadOnlyList<int> EpisodeIds,
    string? InfoHash, string? Indexer, string? Quality, string? Reason, DateTimeOffset Date);

public sealed record BlocklistPage(int Total, IReadOnlyList<BlocklistItem> Items);

public static class BlocklistEndpoints
{
    public const string ManualReason = "Removed and blocklisted by user";

    public static IEndpointRouteBuilder MapBlocklistEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/blocklist").WithTags("Blocklist");

        group.MapGet("/", ListAsync);
        group.MapDelete("/{id:int}", RemoveAsync);
        group.MapDelete("/", ClearAsync);

        // Downloads page: remove a torrent (with its data), blocklist its release and, when enabled, search for another.
        app.MapPost("/api/v1/downloads/{hash}/blocklist", BlocklistDownloadAsync).WithTags("Downloads");

        // History: blocklist the release of a grab or a failure. A download of it that is still pending is removed
        // (and replaced, when enabled), like on the Downloads page.
        app.MapPost("/api/v1/history/{id:int}/blocklist", BlocklistHistoryAsync).WithTags("History");

        return app;
    }

    private static async Task<BlocklistPage> ListAsync(int? page, int? pageSize, int? movieId, int? seriesId, KrakarrDbContext db, CancellationToken ct)
    {
        var size = Math.Clamp(pageSize ?? 50, 1, 500);
        var query = db.Blocklist.AsNoTracking();
        if (movieId is { } mid) query = query.Where(b => b.MovieId == mid);
        if (seriesId is { } sid) query = query.Where(b => b.SeriesId == sid);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(b => b.Date).ThenByDescending(b => b.Id)
            .Skip((Math.Max(page ?? 1, 1) - 1) * size).Take(size)
            .Select(b => new
            {
                b.Id, b.SourceTitle, b.MovieId, b.SeriesId, b.EpisodeIds, b.InfoHash, b.Indexer, b.QualityId, b.Reason, b.Date,
                MediaTitle = b.MovieId != null
                    ? db.Movies.Where(m => m.Id == b.MovieId).Select(m => m.Title).FirstOrDefault()
                    : db.Series.Where(s => s.Id == b.SeriesId).Select(s => s.Title).FirstOrDefault(),
            })
            .ToListAsync(ct);
        return new BlocklistPage(total, rows.Select(b => new BlocklistItem(
            b.Id, b.SourceTitle, b.MovieId, b.SeriesId, b.MediaTitle, b.EpisodeIds, b.InfoHash, b.Indexer,
            b.QualityId is { } q ? Qualities.FindById(q).Name : null, b.Reason, b.Date)).ToList());
    }

    private static async Task<IResult> RemoveAsync(int id, KrakarrDbContext db, CancellationToken ct) =>
        await db.Blocklist.Where(b => b.Id == id).ExecuteDeleteAsync(ct) > 0 ? Results.NoContent() : Results.NotFound();

    private static async Task<IResult> ClearAsync(KrakarrDbContext db, CancellationToken ct)
    {
        await db.Blocklist.ExecuteDeleteAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> BlocklistDownloadAsync(string hash, KrakarrDbContext db, FailedDownloads failed, CancellationToken ct)
    {
        var key = hash.ToLowerInvariant();
        var download = await db.Downloads.FirstOrDefaultAsync(d => d.InfoHash == key, ct);
        if (download is null) return Results.NotFound();
        await failed.MarkFailedAsync(download, ManualReason, byUser: true, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> BlocklistHistoryAsync(int id, KrakarrDbContext db, FailedDownloads failed, CancellationToken ct)
    {
        var entry = await db.History.AsNoTracking().FirstOrDefaultAsync(h => h.Id == id, ct);
        if (entry is null) return Results.NotFound();
        if (entry.EventType is not (HistoryEventType.Grabbed or HistoryEventType.DownloadFailed))
        {
            return Results.Problem("Only grabbed or failed releases can be blocklisted.", statusCode: StatusCodes.Status400BadRequest);
        }

        var download = await db.Downloads
            .Where(d => d.Name == entry.SourceTitle && !d.Imported)
            .Where(d => entry.MovieId != null ? d.MovieId == entry.MovieId : d.SeriesId == entry.SeriesId)
            .FirstOrDefaultAsync(ct);
        if (download is { ImportMessage: null })
        {
            await failed.MarkFailedAsync(download, ManualReason, byUser: true, ct);
        }
        else if (download is not null)
        {
            await failed.BlocklistAsync(download, ManualReason, forceRemove: true, ct); // its failure is already recorded
        }
        else
        {
            await failed.BlocklistAsync(entry, "Blocklisted by user", ct);
        }

        return Results.NoContent();
    }
}
