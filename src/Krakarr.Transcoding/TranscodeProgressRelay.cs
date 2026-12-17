using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Krakarr.Transcoding;

/// <summary>
/// Sends the progress of running re-encodes to all staff as <see cref="TranscodeEvents.Progress"/>, for the re-encoding
/// queue. The jobs' background tasks only tell whoever queued them (or staff, for automatic ones), so without this a job
/// queued by one manager would show no progress to the others. Relays what <see cref="BackgroundTasks"/> publishes, so it
/// is throttled the same way.
/// </summary>
public sealed class TranscodeProgressRelay(BackgroundTasks tasks, IEventHub eventHub, ILogger<TranscodeProgressRelay> logger) : IHostedService
{
    private const string Prefix = "transcode.";

    /// <summary>Where the running job <paramref name="jobId"/> is, from its background task; null when it isn't tracked.</summary>
    public static TranscodeProgressDto? Progress(BackgroundTasks tasks, int jobId)
    {
        if (tasks.Find(TranscodeRunner.TaskId(jobId)) is not { IsFinished: false, Started: not null } task) return null;
        double? percent = task.Percent is { } p ? Math.Floor(p) : null;
        return new TranscodeProgressDto(jobId, task.Message, percent, task.RemainingSeconds);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        tasks.ProgressChanged += OnProgress;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        tasks.ProgressChanged -= OnProgress;
        return Task.CompletedTask;
    }

    private void OnProgress(BackgroundTaskProgress progress)
    {
        if (!progress.Id.StartsWith(Prefix, StringComparison.Ordinal)
            || !int.TryParse(progress.Id.AsSpan(Prefix.Length), out var jobId)) return;
        _ = PublishAsync(new TranscodeProgressDto(jobId, progress.Message, progress.Percent, progress.RemainingSeconds));
    }

    private async Task PublishAsync(TranscodeProgressDto progress)
    {
        try
        {
            await eventHub.PublishAsync(TranscodeEvents.Progress, progress);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not publish the progress of re-encode {Job}", progress.JobId);
        }
    }
}
