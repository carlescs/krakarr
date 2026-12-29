using Krakarr.Core.Events;
using Krakarr.Core.Hosting;
using Krakarr.Core.Push;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Krakarr.Core.Health;

/// <summary>
/// Runs every <see cref="IHealthCheck"/> every <see cref="Interval"/> and shortly after <see cref="RequestCheck"/>, keeps
/// the latest <see cref="HealthReport"/>, and tells the UI when it changes (<see cref="EventNames.HealthUpdated"/>, plus
/// <see cref="EventNames.NotificationsUpdated"/> when problems appear, go away or change severity). New errors are also
/// pushed to admins' phones.
/// </summary>
public sealed class HealthMonitor(
    IServiceScopeFactory scopeFactory,
    IEventHub events,
    TimeProvider time,
    ILogger<HealthMonitor> logger,
    IPushNotifier? push = null,
    InstanceLease? instance = null) : BackgroundService, IHealthMonitor
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Wait after a request before running, so a burst of requests (several indexers failing at once) runs once.</summary>
    internal TimeSpan Debounce { get; init; } = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _requested = new(0, 1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile HealthReport _current = HealthReport.Empty;

    /// <summary>
    /// When each problem with <see cref="HealthProblem.NotifyEvery"/> was last brought back to the bell, kept after it
    /// goes away so one that flaps doesn't come back on every return. Only touched under <see cref="_gate"/>; entries go
    /// once their interval is over, so it holds a handful of ids at most.
    /// </summary>
    private readonly Dictionary<string, (DateTimeOffset At, TimeSpan Every)> _notified = [];

    /// <summary>
    /// When each error was last pushed to phones, so one that flaps between runs pushes at most once per
    /// <see cref="PushEvery"/>. Only touched under <see cref="_gate"/>; pruned on every run.
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _pushed = [];

    private static readonly TimeSpan PushEvery = TimeSpan.FromHours(6);

    public HealthReport Current => _current;

    public void RequestCheck()
    {
        try
        {
            _requested.Release();
        }
        catch (SemaphoreFullException)
        {
            // A run is already requested.
        }
    }

    public async Task<HealthReport> CheckNowAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await RunAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (instance is not null) await instance.WhenActiveAsync(stoppingToken);
        var wait = InitialDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await _requested.WaitAsync(wait, stoppingToken)) await Task.Delay(Debounce, time, stoppingToken);
                // Requests made during the delay are covered by this run.
                while (await _requested.WaitAsync(0, stoppingToken))
                {
                }

                await CheckNowAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Health checks failed");
            }

            wait = Interval;
        }
    }

    private async Task<HealthReport> RunAsync(CancellationToken ct)
    {
        var previous = _current;
        var before = previous.Issues.ToDictionary(i => i.Id);
        var now = time.GetUtcNow();
        var issues = new List<HealthIssue>();

        using (var scope = scopeFactory.CreateScope())
        {
            foreach (var check in scope.ServiceProvider.GetServices<IHealthCheck>())
            {
                var problems = await CheckAsync(check, ct);
                foreach (var p in problems.DistinctBy(p => p.Key))
                {
                    issues.Add(ToIssue(check, p, before, now));
                }
            }
        }

        foreach (var (id, _) in _notified.Where(e => now - e.Value.At >= e.Value.Every).ToList())
        {
            _notified.Remove(id);
        }

        // Errors first, then in check order (the order the checks were registered).
        var ordered = issues.OrderByDescending(i => i.Severity).ToList();
        var report = new HealthReport(time.GetUtcNow(), ordered);
        _current = report;
        await AnnounceAsync(previous, report, ct);
        return report;
    }

    /// <summary>Runs one check with a timeout; a check that throws or times out reports that it could not run.</summary>
    private async Task<IReadOnlyList<HealthProblem>> CheckAsync(IHealthCheck check, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CheckTimeout);
            return await check.CheckAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Health check {Check} failed", check.Id);
            var message = ex is OperationCanceledException ? $"Timed out after {CheckTimeout.TotalSeconds:0} seconds" : ex.Message;
            return [new HealthProblem("failed", HealthSeverity.Warning, $"The check could not run: {message}")];
        }
    }

    private HealthIssue ToIssue(IHealthCheck check, HealthProblem p, Dictionary<string, HealthIssue> before, DateTimeOffset now)
    {
        var id = $"{check.Id}.{p.Key}";
        // A problem that gets worse (more severe, or standing for more things, such as another failing
        // indexer) is new again and shows up again in the bell even if dismissed; one that only eases, such
        // as an indexer recovering, is not.
        var count = Math.Max(1, p.Count);
        var since = before.TryGetValue(id, out var old) && old.Severity >= p.Severity && old.Count >= count ? old.Since : now;
        if (p.NotifyEvery is { } every && every > TimeSpan.Zero)
        {
            // Throttled: reappearing or getting worse within the interval keeps the last notified time.
            if (since == now && _notified.TryGetValue(id, out var last) && now - last.At < every) since = last.At;
            if (since == now) _notified[id] = (now, every);
        }

        return new HealthIssue(id, check.Id, check.Name, p.Severity, p.Message, p.Link, since, count, p.NotifyEvery);
    }

    private async Task AnnounceAsync(HealthReport previous, HealthReport current, CancellationToken ct)
    {
        var before = previous.Issues.ToDictionary(i => i.Id);
        var after = current.Issues.ToDictionary(i => i.Id);
        foreach (var issue in current.Issues.Where(i => !before.TryGetValue(i.Id, out var old) || old.Severity != i.Severity))
        {
            logger.LogWarning("Health {Severity}: {CheckName}: {Message}", issue.Severity, issue.CheckName, issue.Message);
            if (issue.Severity == HealthSeverity.Error && push is not null && !_pushed.ContainsKey(issue.Id))
            {
                _pushed[issue.Id] = current.CheckedAt ?? time.GetUtcNow();
                push.Send(new PushMessage(PushKind.Health, issue.CheckName, issue.Message, issue.Link ?? "/settings/health", $"health-{issue.Id}"));
            }
        }

        var now = time.GetUtcNow();
        foreach (var (id, at) in _pushed.Where(p => now - p.Value >= PushEvery).ToList()) _pushed.Remove(id);

        foreach (var issue in previous.Issues.Where(i => !after.ContainsKey(i.Id)))
        {
            logger.LogInformation("Health problem resolved: {CheckName}: {Message}", issue.CheckName, issue.Message);
        }

        // The bell shows the messages too, so any change to them is a notification change.
        var changed = before.Count != after.Count
            || current.Issues.Any(i => !before.TryGetValue(i.Id, out var old) || old with { Since = i.Since } != i);

        try
        {
            await events.PublishAsync(EventNames.HealthUpdated, null, ct);
            if (changed) await events.PublishAsync(EventNames.NotificationsUpdated, null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not publish the health report");
        }
    }
}

public static class HealthServiceCollectionExtensions
{
    public static IServiceCollection AddKrakarrHealth(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IStorageProbe, StorageProbe>();
        services.TryAddSingleton<HealthValidationCache>();
        services.TryAddSingleton<HealthMonitor>();
        services.TryAddSingleton<IHealthMonitor>(sp => sp.GetRequiredService<HealthMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<HealthMonitor>());
        return services;
    }
}
