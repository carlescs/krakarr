using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Transcoding;

/// <summary>
/// Sums over finished jobs. <see cref="Encoded"/> counts successes; byte and time sums cover only those, except
/// <see cref="EncodeSeconds"/>/<see cref="MediaSeconds"/>, which also count "not worth it" encodes (they ran ffmpeg too)
/// and only jobs where both are known, so their ratio is the encode speed.
/// </summary>
public sealed record TranscodeTotalsDto(
    int Encoded, int Skipped, int Failed, int Cancelled, int HardwareEncodes, long SourceBytes, long OutputBytes,
    double EncodeSeconds, double MediaSeconds);

public sealed record TranscodeEncoderStatsDto(string Encoder, bool Hardware, TranscodeTotalsDto Totals);
public sealed record TranscodeCodecStatsDto(string? SourceCodec, string? TargetCodec, TranscodeTotalsDto Totals);
public sealed record TranscodeRuleStatsDto(string? Rule, TranscodeTotalsDto Totals);

/// <summary>One day or month of the timeline, starting at <paramref name="Start"/> (in the caller's time zone).</summary>
public sealed record TranscodeBucketDto(DateOnly Start, int Encoded, int Skipped, int Failed, long SavedBytes);

public sealed record TranscodeStatisticsDto(
    int? Days, string Bucket, TranscodeTotalsDto Totals, IReadOnlyList<TranscodeBucketDto> Timeline,
    IReadOnlyList<TranscodeEncoderStatsDto> Encoders, IReadOnlyList<TranscodeCodecStatsDto> Codecs, IReadOnlyList<TranscodeRuleStatsDto> Rules);

/// <summary>
/// Statistics of finished re-encodes over a period: totals, a per-day (or per-month) timeline and breakdowns by encoder,
/// codec and rule. The breakdowns come from one grouped query, whose groups are bounded by the combinations of encoder,
/// codecs, rule and status; the timeline streams four columns per job and keeps only the buckets.
/// </summary>
public sealed class TranscodeStatistics(KrakarrDbContext db, TimeProvider time)
{
    public static readonly int[] Periods = [7, 30, 90, 365];
    /// <summary>Periods up to this many days get a bar per day; longer ones (and all time) one per month.</summary>
    public const int DailyUpTo = 90;
    private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);

    private static readonly TranscodeJobStatus[] Finished =
        [TranscodeJobStatus.Succeeded, TranscodeJobStatus.Skipped, TranscodeJobStatus.Failed, TranscodeJobStatus.Cancelled];

    /// <param name="days">The last N days, or null for all time.</param>
    /// <param name="offset">The caller's offset from UTC, so days start at their midnight.</param>
    public async Task<TranscodeStatisticsDto> GetAsync(int? days, TimeSpan offset, CancellationToken ct)
    {
        offset = Clamp(offset);
        var today = DateOnly.FromDateTime(time.GetUtcNow().ToOffset(offset).DateTime);
        var first = days is { } d ? today.AddDays(1 - d) : (DateOnly?)null;

        var query = db.TranscodeJobs.AsNoTracking().Where(j => Finished.Contains(j.Status) && j.Finished != null);
        if (first is { } day)
        {
            // In UTC: PostgreSQL takes no other offset, and SQLite compares the stored values as they are.
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset).ToUniversalTime();
            query = query.Where(j => j.Finished >= since);
        }

        var groups = await GroupsAsync(query, ct);
        var monthly = days is not { } span || span > DailyUpTo;
        var timeline = await TimelineAsync(query, monthly, offset, ct);

        return new TranscodeStatisticsDto(
            days,
            monthly ? "month" : "day",
            Sum(groups),
            Fill(timeline, first ?? timeline.Keys.DefaultIfEmpty(today).Min(), today, monthly),
            groups.Where(g => g.Encoder is not null).GroupBy(g => (g.Encoder!, g.Hardware))
                .Select(g => new TranscodeEncoderStatsDto(g.Key.Item1, g.Key.Hardware, Sum(g))).OrderByDescending(e => e.Totals.Encoded).ThenBy(e => e.Encoder).ToList(),
            groups.Where(g => g.Status is TranscodeJobStatus.Succeeded or TranscodeJobStatus.Skipped).GroupBy(g => (g.SourceCodec, g.TargetCodec))
                .Select(g => new TranscodeCodecStatsDto(g.Key.SourceCodec, g.Key.TargetCodec, Sum(g))).OrderByDescending(c => c.Totals.Encoded).ToList(),
            groups.GroupBy(g => g.Rule)
                .Select(g => new TranscodeRuleStatsDto(g.Key, Sum(g))).OrderByDescending(r => r.Totals.Encoded).ThenBy(r => r.Rule).ToList());
    }

    private static TimeSpan Clamp(TimeSpan offset)
    {
        if (offset < -MaxOffset) return -MaxOffset;
        return offset > MaxOffset ? MaxOffset : offset;
    }

    /// <summary>One row per encoder, codecs, rule and status, with the sums the breakdowns need.</summary>
    private static Task<List<Group>> GroupsAsync(IQueryable<TranscodeJob> query, CancellationToken ct) => query
        .GroupBy(j => new { j.Encoder, j.Hardware, j.SourceCodec, j.TargetCodec, j.RuleName, j.Status })
        .Select(g => new Group(
            g.Key.Encoder, g.Key.Hardware, g.Key.SourceCodec, g.Key.TargetCodec, g.Key.RuleName, g.Key.Status, g.Count(),
            g.Sum(j => j.SourceSize),
            g.Sum(j => j.OutputSize ?? 0),
            g.Sum(j => j.EncodeSeconds != null && j.DurationSeconds != null ? j.EncodeSeconds.Value : 0),
            g.Sum(j => j.EncodeSeconds != null && j.DurationSeconds != null ? j.DurationSeconds.Value : 0)))
        .ToListAsync(ct);

    private sealed record Group(
        string? Encoder, bool Hardware, string? SourceCodec, string? TargetCodec, string? Rule, TranscodeJobStatus Status, int Count,
        long SourceBytes, long OutputBytes, double EncodeSeconds, double MediaSeconds);

    private static TranscodeTotalsDto Sum(IEnumerable<Group> groups)
    {
        int encoded = 0, skipped = 0, failed = 0, cancelled = 0, hardware = 0;
        long source = 0, output = 0;
        double encode = 0, media = 0;
        foreach (var g in groups)
        {
            switch (g.Status)
            {
                case TranscodeJobStatus.Succeeded:
                    encoded += g.Count;
                    if (g.Hardware) hardware += g.Count;
                    source += g.SourceBytes;
                    output += g.OutputBytes;
                    break;
                case TranscodeJobStatus.Skipped: skipped += g.Count; break;
                case TranscodeJobStatus.Failed: failed += g.Count; break;
                case TranscodeJobStatus.Cancelled: cancelled += g.Count; break;
            }

            if (g.Status is TranscodeJobStatus.Succeeded or TranscodeJobStatus.Skipped)
            {
                encode += g.EncodeSeconds;
                media += g.MediaSeconds;
            }
        }

        return new(encoded, skipped, failed, cancelled, hardware, source, output, Math.Round(encode, 1), Math.Round(media, 1));
    }

    /// <summary>Streams the finished jobs and adds each to its bucket; only the buckets stay in memory.</summary>
    private static async Task<Dictionary<DateOnly, TranscodeBucketDto>> TimelineAsync(
        IQueryable<TranscodeJob> query, bool monthly, TimeSpan offset, CancellationToken ct)
    {
        var buckets = new Dictionary<DateOnly, TranscodeBucketDto>();
        var rows = query.Select(j => new { j.Finished, j.Status, j.SourceSize, j.OutputSize }).AsAsyncEnumerable();
        await foreach (var row in rows.WithCancellation(ct))
        {
            var key = BucketOf(DateOnly.FromDateTime(row.Finished!.Value.ToOffset(offset).DateTime), monthly);
            var b = buckets.GetValueOrDefault(key) ?? new TranscodeBucketDto(key, 0, 0, 0, 0);
            buckets[key] = row.Status switch
            {
                TranscodeJobStatus.Succeeded => b with { Encoded = b.Encoded + 1, SavedBytes = b.SavedBytes + (row.SourceSize - (row.OutputSize ?? row.SourceSize)) },
                TranscodeJobStatus.Skipped => b with { Skipped = b.Skipped + 1 },
                TranscodeJobStatus.Failed => b with { Failed = b.Failed + 1 },
                _ => b,
            };
        }

        return buckets;
    }

    private static DateOnly BucketOf(DateOnly day, bool monthly) => monthly ? new DateOnly(day.Year, day.Month, 1) : day;

    /// <summary>Every bucket from <paramref name="first"/> to <paramref name="last"/>, empty ones included.</summary>
    private static List<TranscodeBucketDto> Fill(Dictionary<DateOnly, TranscodeBucketDto> buckets, DateOnly first, DateOnly last, bool monthly)
    {
        List<TranscodeBucketDto> result = [];
        for (var key = BucketOf(first, monthly); key <= last; key = monthly ? key.AddMonths(1) : key.AddDays(1))
            result.Add(buckets.GetValueOrDefault(key) ?? new TranscodeBucketDto(key, 0, 0, 0, 0));
        return result;
    }
}
