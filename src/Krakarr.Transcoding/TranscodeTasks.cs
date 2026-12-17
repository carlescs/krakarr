using System.Globalization;
using Krakarr.Core.Domain;
using Krakarr.Core.Health;
using Krakarr.Core.Jobs;
using Krakarr.Core.Notifications;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Transcoding;

/// <summary>
/// Scans the whole library for files the rules match and queues them, every <see cref="TranscodeSettings.ScanIntervalHours"/>.
/// A scan started from the re-encoding page reports what it found to <see cref="BackgroundTasks"/> (the tasks menu of
/// whoever started it); scheduled ones don't, so they don't fill the menu.
/// </summary>
public sealed class TranscodeScanTask(
    TranscodeScanner scanner, ISettingsService settings, TranscodeWorker worker, TranscodeScanRequests requests, BackgroundTasks tasks) : IScheduledTask
{
    public const string TaskId = "transcode-scan";
    public const string TaskKind = "transcode-scan";

    public string Name => "Scan library for re-encoding";
    public TimeSpan Interval => TimeSpan.FromHours(24);
    public TimeSpan InitialDelay => TimeSpan.FromMinutes(5);

    public async ValueTask<TimeSpan?> GetIntervalAsync(CancellationToken cancellationToken)
    {
        var s = await settings.GetAsync<TranscodeSettings>(cancellationToken);
        return s.Enabled ? s.ScanInterval : null;
    }

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var request = requests.Take();
        var cancel = request is { } r ? tasks.Queue(TaskId, TaskKind, "Scan library for re-encoding", "/transcoding", r.OwnerId) : CancellationToken.None;
        try
        {
            var s = await settings.GetAsync<TranscodeSettings>(cancellationToken);
            if (!s.Enabled)
            {
                if (request is not null) tasks.Complete(TaskId, false, "Re-encoding is off");
                return;
            }

            if (request is not null) tasks.Stage(TaskId, "Checking the library…");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cancel);
            var result = await scanner.ScanAsync(new TranscodeScope(), queue: true, TranscodeTrigger.Scan, ct: linked.Token);
            if (result.Queued > 0) worker.Wake();
            if (request is not null) tasks.Complete(TaskId, true, Describe(result));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            tasks.Complete(TaskId, false, BackgroundTasks.CancelledMessage, cancelled: true);
        }
        catch (Exception ex) when (request is not null)
        {
            tasks.Complete(TaskId, false, ex is OperationCanceledException ? BackgroundTasks.CancelledMessage : ex.Message,
                cancelled: ex is OperationCanceledException);
            throw;
        }
    }

    /// <summary>"Queued 3 of 1,200 files" or "Nothing to queue in 1,200 files: H.264 → HEVC: in the library for less than 14 days".</summary>
    public static string Describe(TranscodeScanResult result)
    {
        if (result.Queued > 0) return string.Create(CultureInfo.InvariantCulture, $"Queued {result.Queued:N0} of {result.Checked:N0} file(s)");
        var nothing = string.Create(CultureInfo.InvariantCulture, $"Nothing to queue in {result.Checked:N0} file(s)");
        return result.Reason is { } reason ? $"{nothing}: {reason}" : nothing;
    }
}

/// <summary>
/// A scan asked for from the re-encoding page, waiting for <see cref="TranscodeScanTask"/> to pick it up: who asked, so
/// the outcome shows in their tasks menu.
/// </summary>
public sealed class TranscodeScanRequests
{
    public sealed record Request(int? OwnerId);

    private readonly Lock _gate = new();
    private Request? _pending;

    /// <summary>Records a request; returns the one it replaces, for <see cref="Restore"/>.</summary>
    public Request? Add(int? ownerId)
    {
        lock (_gate)
        {
            var previous = _pending;
            _pending = new(ownerId);
            return previous;
        }
    }

    /// <summary>Puts back what <see cref="Add"/> replaced, when the scan wasn't started (one was already running or due).</summary>
    public void Restore(Request? previous)
    {
        lock (_gate) _pending = previous;
    }

    public Request? Take()
    {
        lock (_gate)
        {
            var request = _pending;
            _pending = null;
            return request;
        }
    }
}

/// <summary>
/// With <see cref="TranscodeSettings.AfterImport"/>, checks files imported since the last run every few minutes, so
/// new files are queued soon after they arrive (rules with a minimum age leave them for the scheduled scan). Also
/// prunes old history: failed and cancelled jobs after <see cref="KeepHistory"/>; successes and "not worth it" marks stay.
/// </summary>
public sealed class TranscodeImportTask(
    TranscodeScanner scanner, ISettingsService settings, TranscodeWorker worker, KrakarrDbContext db, TimeProvider time, TranscodeImportWatermark watermark) : IScheduledTask
{
    public static readonly TimeSpan KeepHistory = TimeSpan.FromDays(90);

    public string Name => "Re-encode new imports";
    public TimeSpan Interval => TimeSpan.FromMinutes(5);
    public TimeSpan InitialDelay => TimeSpan.FromMinutes(2);

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var cutoff = now - KeepHistory;
        await db.TranscodeJobs.Where(j => (j.Status == TranscodeJobStatus.Failed || j.Status == TranscodeJobStatus.Cancelled) && j.Finished < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        var since = watermark.Advance(now);
        var s = await settings.GetAsync<TranscodeSettings>(cancellationToken);
        if (!s.Enabled || !s.AfterImport || since is null) return;
        var result = await scanner.ScanAsync(new TranscodeScope(AddedSince: since), queue: true, TranscodeTrigger.Import, ct: cancellationToken);
        if (result.Queued > 0) worker.Wake();
    }
}

/// <summary>When the import check last ran (in memory: after a restart, the scheduled scan catches up).</summary>
public sealed class TranscodeImportWatermark(TimeProvider time)
{
    private readonly Lock _gate = new();
    private DateTimeOffset _last = time.GetUtcNow();

    /// <summary>Moves the mark to <paramref name="now"/> and returns where it was.</summary>
    public DateTimeOffset? Advance(DateTimeOffset now)
    {
        lock (_gate)
        {
            var previous = _last;
            _last = now;
            return previous;
        }
    }
}

/// <summary>Warns when re-encoding is on but nothing can encode what the rules ask for.</summary>
public sealed class TranscodeHealthCheck(ISettingsService settings, EncoderDetection detection) : IHealthCheck
{
    public string Id => "transcoding";
    public string Name => "Re-encoding";

    public async Task<IReadOnlyList<HealthProblem>> CheckAsync(CancellationToken ct = default)
    {
        var s = await settings.GetAsync<TranscodeSettings>(ct);
        if (!s.Enabled) return [];
        // Detection runs at startup and on demand; a health run never starts the test encodes itself.
        if (detection.Current is not { } capabilities) return [];
        if (capabilities.Error is { } error) return [new("ffmpeg", HealthSeverity.Error, $"Re-encoding is on but can't run: {error}", "/transcoding/encoders")];
        var rules = (await settings.GetAsync<TranscodeRuleSet>(ct)).Rules.Where(r => r.Enabled).ToList();
        List<HealthProblem> problems = [];
        foreach (var codec in rules.Select(r => r.Action.Codec).Distinct())
        {
            if (!capabilities.Works(codec))
                problems.Add(new($"encoder.{codec}", HealthSeverity.Warning,
                    $"No working {CodecNames.Display(codec)} encoder: rules encoding to {CodecNames.Display(codec)} queue nothing", "/transcoding/encoders"));
        }

        return problems;
    }
}

/// <summary>Tells staff about re-encodes that failed in the last week (the bell links to the history).</summary>
public sealed class TranscodeNotificationSource(KrakarrDbContext db, TimeProvider time) : INotificationSource
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    public async Task<IReadOnlyList<Notification>> GetAsync(NotificationContext context, CancellationToken ct = default)
    {
        if (!context.IsStaff) return [];
        var since = time.GetUtcNow() - Window;
        var failed = db.TranscodeJobs.AsNoTracking().Where(j => j.Status == TranscodeJobStatus.Failed && j.Finished >= since);
        var count = await failed.CountAsync(ct);
        if (count == 0) return [];
        var latest = await failed.OrderByDescending(j => j.Finished).Select(j => j.Finished).FirstOrDefaultAsync(ct);
        return
        [
            new Notification("transcoding.failed", "transcode",
                count == 1 ? "A re-encode failed" : $"{count} re-encodes failed",
                "See the re-encoding history for the reasons", "/transcoding/history", count, NotificationSeverity.Warning, latest),
        ];
    }
}
