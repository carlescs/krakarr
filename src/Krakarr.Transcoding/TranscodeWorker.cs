using System.Collections.Concurrent;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Hosting;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Krakarr.Transcoding;

/// <summary>State of the queue as shown in the UI.</summary>
public sealed record TranscodeQueueState(bool Enabled, bool Paused, bool InWindow, bool CanPauseProcesses, IReadOnlyList<int> Running);

/// <summary>
/// Runs queued jobs, <see cref="TranscodeSettings.Workers"/> at a time, inside the time window. The queue lives in the
/// database, so it survives restarts: jobs that were running when Krakarr stopped are queued again at startup and their
/// scratch files deleted. Pausing suspends the running ffmpeg processes (SIGSTOP) and starts nothing new; the end of
/// the window (or turning the feature off) stops them and puts them back in the queue.
/// </summary>
public sealed class TranscodeWorker(
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<TranscodeWorker> logger,
    InstanceLease? instance = null) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<int, (TranscodeJobControl Control, Task Run)> _running = new();
    private readonly SemaphoreSlim _signal = new(0);
    private volatile bool _paused;
    private volatile bool _inWindow = true;
    private volatile bool _enabled;

    public TranscodeQueueState State => new(_enabled, _paused, _inWindow, Core.Processes.ExternalProcess.CanSuspend, _running.Keys.Order().ToList());

    /// <summary>Looks at the queue now (a job was queued, settings changed).</summary>
    public void Wake()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    public void Pause()
    {
        _paused = true;
        foreach (var (control, _) in _running.Values) control.Pause();
        _ = PublishAsync();
    }

    public void Resume()
    {
        _paused = false;
        foreach (var (control, _) in _running.Values) control.Resume();
        Wake();
        _ = PublishAsync();
    }

    /// <summary>Stops a running job for good (it ends as cancelled). False when it isn't running.</summary>
    public bool Cancel(int jobId)
    {
        if (!_running.TryGetValue(jobId, out var entry)) return false;
        entry.Control.Resume();
        entry.Control.Stop(requeue: false);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // CleanUpAsync requeues running jobs and deletes their files: never while another instance is still encoding them.
        if (instance is not null) await instance.WhenActiveAsync(stoppingToken);
        try
        {
            await CleanUpAsync(stoppingToken);
            await DetectAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not prepare the re-encoding queue");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Re-encoding queue failed");
            }

            try
            {
                await _signal.WaitAsync(Poll, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Jobs see the stopping token, put themselves back in the queue and save; wait for that.
        foreach (var (control, _) in _running.Values) control.Resume();
        await Task.WhenAll(_running.Values.Select(r => r.Run));
    }

    private async Task TickAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var settings = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<TranscodeSettings>(ct);
        var wasInWindow = _inWindow;
        _enabled = settings.Enabled;
        _inWindow = settings.InWindow(TimeOnly.FromDateTime(time.GetLocalNow().DateTime));
        if (wasInWindow != _inWindow) await PublishAsync();

        if (!settings.Enabled || !_inWindow)
        {
            foreach (var (control, _) in _running.Values)
            {
                control.Resume();
                control.Stop(requeue: true);
            }

            return;
        }

        if (_paused) return;
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        while (_running.Count < settings.WorkerCount)
        {
            var busy = _running.Keys.ToList();
            var next = await db.TranscodeJobs.AsNoTracking()
                .Where(j => j.Status == TranscodeJobStatus.Queued && !busy.Contains(j.Id))
                .OrderBy(j => j.Position).ThenBy(j => j.Id).Select(j => (int?)j.Id).FirstOrDefaultAsync(ct);
            if (next is not { } id) break;
            var control = new TranscodeJobControl(id);
            var started = new TaskCompletionSource();
            var run = Task.Run(async () =>
            {
                await started.Task;
                await RunJobAsync(control, ct);
            }, CancellationToken.None);
            _running[id] = (control, run);
            started.SetResult();
        }
    }

    private async Task RunJobAsync(TranscodeJobControl control, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<TranscodeRunner>().RunAsync(control, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Re-encoding job {Id} failed", control.JobId);
        }
        finally
        {
            _running.TryRemove(control.JobId, out _);
            control.Dispose();
            Wake();
        }
    }

    /// <summary>Queues jobs that were running when Krakarr stopped again and deletes scratch files left behind.</summary>
    private async Task CleanUpAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var interrupted = await db.TranscodeJobs.Where(j => j.Status == TranscodeJobStatus.Running || j.TempPath != null).ToListAsync(ct);
        foreach (var job in interrupted)
        {
            TranscodeRunner.DeleteQuietly(job.TempPath);
            job.TempPath = null;
            if (job.Status != TranscodeJobStatus.Running) continue;
            job.Status = TranscodeJobStatus.Queued;
            job.Started = null;
            job.Message = "Interrupted when Krakarr stopped; queued again";
        }

        if (interrupted.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Queued {Count} interrupted re-encodes again", interrupted.Count(j => j.Status == TranscodeJobStatus.Queued));
        }

        var settings = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<TranscodeSettings>(ct);
        if (!string.IsNullOrWhiteSpace(settings.CacheDirectory) && Directory.Exists(settings.CacheDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(settings.CacheDirectory).Where(TranscodeRunner.IsTempFile))
                TranscodeRunner.DeleteQuietly(file);
        }
    }

    private async Task DetectAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var settings = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<TranscodeSettings>(ct);
        if (settings.Enabled) await scope.ServiceProvider.GetRequiredService<EncoderDetection>().DetectAsync(settings, ct);
    }

    private async Task PublishAsync()
    {
        try
        {
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IEventHub>().PublishAsync(TranscodeEvents.QueueUpdated, null);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not publish the queue state");
        }
    }
}
