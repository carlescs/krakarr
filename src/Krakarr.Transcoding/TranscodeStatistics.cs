using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Transcoding;

/// <summary>
/// Sums over finished re-encodes. <see cref="Encoded"/> counts successes; byte sums cover only those, while
/// <see cref="EncodeSeconds"/>/<see cref="MediaSeconds"/> also count "not worth it" encodes (they ran ffmpeg too) and
/// only jobs where both are known, so their ratio is the encode speed. <see cref="WaitSeconds"/> is the time every
/// counted job waited in the queue; <see cref="MaxSavedBytes"/> the largest saving of one file.
/// </summary>
public sealed record TranscodeTotalsDto(
    int Encoded, int Skipped, int Failed, int Cancelled, int HardwareEncodes, long SourceBytes, long OutputBytes,
    double EncodeSeconds, double MediaSeconds, double WaitSeconds, long MaxSavedBytes);

public sealed record TranscodeEncoderStatsDto(string Encoder, bool Hardware, TranscodeTotalsDto Totals);
public sealed record TranscodeCodecStatsDto(string? SourceCodec, string? TargetCodec, TranscodeTotalsDto Totals);
public sealed record TranscodeRuleStatsDto(string? Rule, TranscodeTotalsDto Totals);
/// <summary>A library's figures; <paramref name="Name"/> is null when the library is unknown or was deleted.</summary>
public sealed record TranscodeLibraryStatsDto(int? LibraryId, string? Name, TranscodeTotalsDto Totals);
public sealed record TranscodeTriggerStatsDto(TranscodeTrigger Trigger, TranscodeTotalsDto Totals);

/// <summary>One day or month of the timeline, starting at <paramref name="Start"/> (in the caller's time zone).</summary>
public sealed record TranscodeBucketDto(DateOnly Start, int Encoded, int Skipped, int Failed, long SavedBytes, double EncodeSeconds);

/// <param name="Since">When the oldest re-encode counted finished, or null when there is none.</param>
public sealed record TranscodeStatisticsDto(
    int? Days, string Bucket, DateTimeOffset? Since, TranscodeTotalsDto Totals, IReadOnlyList<TranscodeBucketDto> Timeline,
    IReadOnlyList<TranscodeEncoderStatsDto> Encoders, IReadOnlyList<TranscodeCodecStatsDto> Codecs, IReadOnlyList<TranscodeRuleStatsDto> Rules,
    IReadOnlyList<TranscodeLibraryStatsDto> Libraries, IReadOnlyList<TranscodeTriggerStatsDto> Triggers);

/// <summary>
/// Statistics of finished re-encodes over a period, from the stored hourly sums (<see cref="TranscodeStat"/>), so they
/// don't depend on the history: totals, a per-day (or per-month) timeline and breakdowns by encoder, codec, rule,
/// library and trigger. The breakdowns come from one grouped query, whose groups are bounded by the combinations of
/// their keys; the timeline streams one row per hour and outcome and keeps only the buckets.
/// </summary>
public sealed class TranscodeStatistics(KrakarrDbContext db, TimeProvider time)
{
    public static readonly IReadOnlyList<int> Periods = [7, 30, 90, 365];
    /// <summary>Periods up to this many days get a bar per day; longer ones (and all time) one per month.</summary>
    public const int DailyUpTo = 90;
    private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);
    /// <summary>An hour counts for the day its middle falls in, which only matters in zones offset by half or quarter hours.</summary>
    private static readonly TimeSpan HalfHour = TimeSpan.FromMinutes(30);

    /// <param name="days">The last N days, or null for all time.</param>
    /// <param name="offset">The caller's offset from UTC, so days start at their midnight.</param>
    public async Task<TranscodeStatisticsDto> GetAsync(int? days, TimeSpan offset, CancellationToken ct)
    {
        offset = Clamp(offset);
        var today = DateOnly.FromDateTime(time.GetUtcNow().ToOffset(offset).DateTime);
        var first = days is { } d ? today.AddDays(1 - d) : (DateOnly?)null;

        var query = db.TranscodeStats.AsNoTracking();
        if (first is { } day)
        {
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset) - HalfHour;
            var fromHour = (long)Math.Ceiling(since.ToUnixTimeSeconds() / 3600d);
            query = query.Where(s => s.Hour >= fromHour);
        }

        var groups = await GroupsAsync(query, ct);
        var monthly = days is not { } span || span > DailyUpTo;
        var (timeline, firstHour) = await TimelineAsync(query, monthly, offset, ct);
        var names = await db.Libraries.AsNoTracking().Select(l => new { l.Id, l.Name }).ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        return new TranscodeStatisticsDto(
            days,
            monthly ? "month" : "day",
            firstHour is { } h ? TranscodeStat.StartOf(h) : null,
            Sum(groups),
            Fill(timeline, first ?? timeline.Keys.DefaultIfEmpty(today).Min(), today, monthly),
            groups.Where(g => g.Encoder is not null).GroupBy(g => (g.Encoder!, g.Hardware))
                .Select(g => new TranscodeEncoderStatsDto(g.Key.Item1, g.Key.Hardware, Sum(g))).OrderByDescending(e => e.Totals.Encoded).ThenBy(e => e.Encoder).ToList(),
            groups.Where(g => g.Status is TranscodeJobStatus.Succeeded or TranscodeJobStatus.Skipped).GroupBy(g => (g.SourceCodec, g.TargetCodec))
                .Select(g => new TranscodeCodecStatsDto(g.Key.SourceCodec, g.Key.TargetCodec, Sum(g))).OrderByDescending(c => c.Totals.Encoded).ToList(),
            groups.GroupBy(g => g.Rule)
                .Select(g => new TranscodeRuleStatsDto(g.Key, Sum(g))).OrderByDescending(r => r.Totals.Encoded).ThenBy(r => r.Rule).ToList(),
            // A deleted library's rows join the unknown ones.
            groups.GroupBy(g => g.LibraryId is { } id && names.ContainsKey(id) ? g.LibraryId : null)
                .Select(g => new TranscodeLibraryStatsDto(g.Key, g.Key is { } id ? names[id] : null, Sum(g)))
                .OrderByDescending(l => Saved(l.Totals)).ThenBy(l => l.Name ?? "\uffff", StringComparer.OrdinalIgnoreCase).ToList(),
            groups.GroupBy(g => g.Trigger)
                .Select(g => new TranscodeTriggerStatsDto(g.Key, Sum(g))).OrderBy(t => t.Trigger).ToList());
    }

    /// <summary>
    /// All-time totals to set one job against: every re-encode, those with its encoder (same hardware or not) and those
    /// with its codecs. A query of the bounded groups, summed here.
    /// </summary>
    public async Task<TranscodeComparisonDto> CompareAsync(string? encoder, bool hardware, string? sourceCodec, string? targetCodec, CancellationToken ct)
    {
        var groups = await GroupsAsync(db.TranscodeStats.AsNoTracking(), ct);
        return new TranscodeComparisonDto(
            Sum(groups),
            encoder is null ? null : Sum(groups.Where(g => g.Encoder == encoder && g.Hardware == hardware)),
            sourceCodec is null && targetCodec is null ? null : Sum(groups.Where(g => g.SourceCodec == sourceCodec && g.TargetCodec == targetCodec)));
    }

    /// <summary>Forgets every stored figure (the history is left as it is).</summary>
    public Task<int> ResetAsync(CancellationToken ct) => db.TranscodeStats.ExecuteDeleteAsync(ct);

    private static long Saved(TranscodeTotalsDto t) => t.SourceBytes - t.OutputBytes;

    private static TimeSpan Clamp(TimeSpan offset)
    {
        if (offset < -MaxOffset) return -MaxOffset;
        return offset > MaxOffset ? MaxOffset : offset;
    }

    /// <summary>One row per encoder, codecs, rule, library, trigger and status, with the sums the breakdowns need.</summary>
    private static Task<List<Group>> GroupsAsync(IQueryable<TranscodeStat> query, CancellationToken ct) => query
        .GroupBy(s => new { s.Encoder, s.Hardware, s.SourceCodec, s.TargetCodec, s.RuleName, s.LibraryId, s.Trigger, s.Status })
        .Select(g => new Group(
            g.Key.Encoder, g.Key.Hardware, g.Key.SourceCodec, g.Key.TargetCodec, g.Key.RuleName, g.Key.LibraryId, g.Key.Trigger, g.Key.Status,
            g.Sum(s => s.Count),
            g.Sum(s => s.SourceBytes),
            g.Sum(s => s.OutputBytes),
            g.Sum(s => s.EncodeSeconds),
            g.Sum(s => s.MediaSeconds),
            g.Sum(s => s.WaitSeconds),
            g.Max(s => s.MaxSavedBytes)))
        .ToListAsync(ct);

    private sealed record Group(
        string? Encoder, bool Hardware, string? SourceCodec, string? TargetCodec, string? Rule, int? LibraryId, TranscodeTrigger Trigger,
        TranscodeJobStatus Status, int Count, long SourceBytes, long OutputBytes, double EncodeSeconds, double MediaSeconds, double WaitSeconds,
        long MaxSavedBytes);

    private static TranscodeTotalsDto Sum(IEnumerable<Group> groups)
    {
        int encoded = 0, skipped = 0, failed = 0, cancelled = 0, hardware = 0;
        long source = 0, output = 0, maxSaved = 0;
        double encode = 0, media = 0, wait = 0;
        foreach (var g in groups)
        {
            switch (g.Status)
            {
                case TranscodeJobStatus.Succeeded:
                    encoded += g.Count;
                    if (g.Hardware) hardware += g.Count;
                    source += g.SourceBytes;
                    output += g.OutputBytes;
                    maxSaved = Math.Max(maxSaved, g.MaxSavedBytes);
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

            wait += g.WaitSeconds;
        }

        return new(encoded, skipped, failed, cancelled, hardware, source, output, Math.Round(encode, 1), Math.Round(media, 1), Math.Round(wait, 1), maxSaved);
    }

    /// <summary>Streams the sums per hour and outcome and adds each to its bucket; only the buckets stay in memory.</summary>
    private static async Task<(Dictionary<DateOnly, TranscodeBucketDto> Buckets, long? FirstHour)> TimelineAsync(
        IQueryable<TranscodeStat> query, bool monthly, TimeSpan offset, CancellationToken ct)
    {
        var buckets = new Dictionary<DateOnly, TranscodeBucketDto>();
        long? firstHour = null;
        var rows = query.GroupBy(s => new { s.Hour, s.Status })
            .Select(g => new
            {
                g.Key.Hour, g.Key.Status, Count = g.Sum(s => s.Count), Saved = g.Sum(s => s.SourceBytes - s.OutputBytes),
                Encode = g.Sum(s => s.EncodeSeconds),
            })
            .AsAsyncEnumerable();
        await foreach (var row in rows.WithCancellation(ct))
        {
            if (firstHour is null || row.Hour < firstHour) firstHour = row.Hour;
            var key = BucketOf(DateOnly.FromDateTime((TranscodeStat.StartOf(row.Hour) + HalfHour).ToOffset(offset).DateTime), monthly);
            var b = buckets.GetValueOrDefault(key) ?? new TranscodeBucketDto(key, 0, 0, 0, 0, 0);
            b = b with { EncodeSeconds = b.EncodeSeconds + row.Encode };
            buckets[key] = row.Status switch
            {
                TranscodeJobStatus.Succeeded => b with { Encoded = b.Encoded + row.Count, SavedBytes = b.SavedBytes + row.Saved },
                TranscodeJobStatus.Skipped => b with { Skipped = b.Skipped + row.Count },
                TranscodeJobStatus.Failed => b with { Failed = b.Failed + row.Count },
                _ => b,
            };
        }

        return (buckets, firstHour);
    }

    private static DateOnly BucketOf(DateOnly day, bool monthly) => monthly ? new DateOnly(day.Year, day.Month, 1) : day;

    /// <summary>Every bucket from <paramref name="first"/> to <paramref name="last"/>, empty ones included.</summary>
    private static List<TranscodeBucketDto> Fill(Dictionary<DateOnly, TranscodeBucketDto> buckets, DateOnly first, DateOnly last, bool monthly)
    {
        List<TranscodeBucketDto> result = [];
        for (var key = BucketOf(first, monthly); key <= last; key = monthly ? key.AddMonths(1) : key.AddDays(1))
            result.Add(buckets.TryGetValue(key, out var b) ? b with { EncodeSeconds = Math.Round(b.EncodeSeconds, 1) } : new TranscodeBucketDto(key, 0, 0, 0, 0, 0));
        return result;
    }
}
