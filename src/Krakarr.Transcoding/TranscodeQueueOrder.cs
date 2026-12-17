using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Transcoding;

/// <summary>Where a job may go in the queue: right before <see cref="BeforeId"/>, or right after <see cref="AfterId"/>.</summary>
public sealed record TranscodeMoveRequest(int? BeforeId = null, int? AfterId = null);

/// <summary>
/// The order of the waiting jobs (<see cref="TranscodeJob.Position"/>, then id). New jobs go <see cref="Gap"/> after
/// the last one, so a moved job usually takes the position halfway between its new neighbours and nothing else changes;
/// only when two neighbours leave no room are the waiting jobs numbered again.
/// </summary>
public static class TranscodeQueueOrder
{
    public const long Gap = 1L << 16;

    public enum MoveResult { Moved, NotFound, NotQueued }

    /// <summary>The position of the last waiting or running job, 0 when none is.</summary>
    public static async Task<long> LastPositionAsync(KrakarrDbContext db, CancellationToken ct) =>
        await db.TranscodeJobs.AsNoTracking()
            .Where(j => j.Status == TranscodeJobStatus.Queued || j.Status == TranscodeJobStatus.Running)
            .MaxAsync(j => (long?)j.Position, ct) ?? 0;

    /// <summary>Moves a waiting job right before or right after another waiting job.</summary>
    public static async Task<MoveResult> MoveAsync(KrakarrDbContext db, int id, TranscodeMoveRequest req, CancellationToken ct)
    {
        var anchorId = req.BeforeId ?? req.AfterId;
        if (anchorId is null || anchorId == id) return MoveResult.NotFound;
        var rows = await db.TranscodeJobs.AsNoTracking().Where(j => j.Id == id || j.Id == anchorId)
            .Select(j => new Slot(j.Id, j.Position, j.Status)).ToListAsync(ct);
        if (rows.Count != 2) return MoveResult.NotFound;
        if (rows.Any(r => r.Status != TranscodeJobStatus.Queued)) return MoveResult.NotQueued;
        var anchor = rows.Single(r => r.Id == anchorId);
        var before = req.BeforeId is not null;

        // The neighbour on the other side of the gap the job goes into (the job itself left out).
        var queued = db.TranscodeJobs.AsNoTracking().Where(j => j.Status == TranscodeJobStatus.Queued && j.Id != id);
        var other = before
            ? await queued.Where(j => j.Position < anchor.Position || (j.Position == anchor.Position && j.Id < anchor.Id))
                .OrderByDescending(j => j.Position).ThenByDescending(j => j.Id).Select(j => new Slot(j.Id, j.Position, j.Status)).FirstOrDefaultAsync(ct)
            : await queued.Where(j => j.Position > anchor.Position || (j.Position == anchor.Position && j.Id > anchor.Id))
                .OrderBy(j => j.Position).ThenBy(j => j.Id).Select(j => new Slot(j.Id, j.Position, j.Status)).FirstOrDefaultAsync(ct);

        long? position = other is null
            ? before ? anchor.Position - Gap : anchor.Position + Gap
            : Between(before ? other.Position : anchor.Position, before ? anchor.Position : other.Position);
        if (position is { } p)
        {
            await db.TranscodeJobs.Where(j => j.Id == id).ExecuteUpdateAsync(u => u.SetProperty(j => j.Position, p), ct);
            return MoveResult.Moved;
        }

        await RenumberAsync(db, id, anchor.Id, before, ct);
        return MoveResult.Moved;
    }

    /// <summary>A position strictly between two others, or null when they leave no room.</summary>
    private static long? Between(long low, long high) => high - low >= 2 ? low + (high - low) / 2 : null;

    /// <summary>Numbers every waiting job again, <see cref="Gap"/> apart, with the job moved next to the anchor.</summary>
    private static async Task RenumberAsync(KrakarrDbContext db, int id, int anchorId, bool before, CancellationToken ct)
    {
        var ids = await db.TranscodeJobs.AsNoTracking().Where(j => j.Status == TranscodeJobStatus.Queued && j.Id != id)
            .OrderBy(j => j.Position).ThenBy(j => j.Id).Select(j => j.Id).ToListAsync(ct);
        var at = ids.IndexOf(anchorId);
        ids.Insert(before ? at : at + 1, id);

        // Running jobs keep their positions; waiting ones start after them, as they run after them.
        var start = await db.TranscodeJobs.AsNoTracking().Where(j => j.Status == TranscodeJobStatus.Running)
            .MaxAsync(j => (long?)j.Position, ct) ?? 0;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        for (var i = 0; i < ids.Count; i++)
        {
            var jobId = ids[i];
            var position = start + (i + 1) * Gap;
            await db.TranscodeJobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(u => u.SetProperty(j => j.Position, position), ct);
        }

        await transaction.CommitAsync(ct);
    }

    private sealed record Slot(int Id, long Position, TranscodeJobStatus Status);
}
