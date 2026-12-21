using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Transcoding;

/// <summary>
/// Adds a job the runner finished to the stored statistics (<see cref="TranscodeStat"/>), so its figures outlive the
/// job in the history. Jobs cancelled before they started never ran and are not counted.
/// </summary>
public static class TranscodeStatsRecorder
{
    public static bool Counts(TranscodeJob job) =>
        job is { Status: TranscodeJobStatus.Succeeded or TranscodeJobStatus.Skipped or TranscodeJobStatus.Failed or TranscodeJobStatus.Cancelled, Finished: not null };

    /// <summary>
    /// Adds the job to its hour's row with an atomic update, or adds a new row to the context, saved by the caller's
    /// next <c>SaveChanges</c>. Run both in one transaction to keep the job and its figures together. Two jobs that end
    /// at once may each start a row; readers sum rows, so that only costs a row.
    /// </summary>
    public static async Task AddAsync(KrakarrDbContext db, TranscodeJob job, CancellationToken ct)
    {
        if (!Counts(job)) return;
        var stat = await FromAsync(db, job, ct);

        var (hour, status, trigger, library, encoder, hardware, source, target, rule) =
            (stat.Hour, stat.Status, stat.Trigger, stat.LibraryId, stat.Encoder, stat.Hardware, stat.SourceCodec, stat.TargetCodec, stat.RuleName);
        var (sourceBytes, outputBytes, encode, media, wait, maxSaved) =
            (stat.SourceBytes, stat.OutputBytes, stat.EncodeSeconds, stat.MediaSeconds, stat.WaitSeconds, stat.MaxSavedBytes);
        var updated = await db.TranscodeStats
            .Where(s => s.Hour == hour && s.Status == status && s.Trigger == trigger && s.LibraryId == library && s.Encoder == encoder
                        && s.Hardware == hardware && s.SourceCodec == source && s.TargetCodec == target && s.RuleName == rule)
            .OrderBy(s => s.Id).Take(1)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Count, s => s.Count + 1)
                .SetProperty(s => s.SourceBytes, s => s.SourceBytes + sourceBytes)
                .SetProperty(s => s.OutputBytes, s => s.OutputBytes + outputBytes)
                .SetProperty(s => s.EncodeSeconds, s => s.EncodeSeconds + encode)
                .SetProperty(s => s.MediaSeconds, s => s.MediaSeconds + media)
                .SetProperty(s => s.WaitSeconds, s => s.WaitSeconds + wait)
                .SetProperty(s => s.MaxSavedBytes, s => s.MaxSavedBytes > maxSaved ? s.MaxSavedBytes : maxSaved), ct);
        if (updated == 0) db.TranscodeStats.Add(stat);
    }

    /// <summary>The job's figures as a row of its own.</summary>
    private static async Task<TranscodeStat> FromAsync(KrakarrDbContext db, TranscodeJob job, CancellationToken ct)
    {
        int? library = null;
        if (job.MovieId is { } movieId)
            library = await db.Movies.AsNoTracking().Where(m => m.Id == movieId).Select(m => (int?)m.LibraryId).FirstOrDefaultAsync(ct);
        else if (job.SeriesId is { } seriesId)
            library = await db.Series.AsNoTracking().Where(s => s.Id == seriesId).Select(s => (int?)s.LibraryId).FirstOrDefaultAsync(ct);

        var keepOriginal = job.Trigger == TranscodeTrigger.Custom && CustomTranscode.Parse(job.Options)?.KeepOriginal == true;
        var saved = job.Status == TranscodeJobStatus.Succeeded && job.OutputSize is not null && !keepOriginal;
        var timed = job is { EncodeSeconds: not null, DurationSeconds: not null };
        var wait = job.Started is { } started ? Math.Max(0, (started - job.Queued).TotalSeconds) : 0;
        return new TranscodeStat
        {
            Hour = TranscodeStat.HourOf(job.Finished!.Value),
            Status = job.Status,
            Trigger = job.Trigger,
            LibraryId = library,
            Encoder = job.Encoder,
            Hardware = job.Hardware,
            SourceCodec = job.SourceCodec,
            TargetCodec = job.TargetCodec,
            RuleName = job.RuleName,
            Count = 1,
            SourceBytes = saved ? job.SourceSize : 0,
            OutputBytes = saved ? job.OutputSize!.Value : 0,
            EncodeSeconds = timed ? job.EncodeSeconds!.Value : 0,
            MediaSeconds = timed ? job.DurationSeconds!.Value : 0,
            WaitSeconds = Math.Round(wait, 1),
            MaxSavedBytes = saved ? Math.Max(0, job.SourceSize - job.OutputSize!.Value) : 0,
        };
    }
}
