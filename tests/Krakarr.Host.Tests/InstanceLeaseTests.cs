using Krakarr.Core.Configuration;
using Krakarr.Core.Events;
using Krakarr.Core.Hosting;
using Krakarr.Core.Jobs;
using Krakarr.Data;
using Krakarr.Host.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Host.Tests;

public sealed class InstanceLeaseTests : IDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private readonly string _dir = Directory.CreateTempSubdirectory("krakarr-lease").FullName;

    private string LockFile => Path.Combine(_dir, "instance.lock");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void The_only_instance_is_active_at_once()
    {
        using var only = InstanceLease.Open(LockFile);
        Assert.True(only.IsActive);
        Assert.Null(only.Problem);
        Assert.True(only.WhenActiveAsync(TestContext.Current.CancellationToken).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_second_instance_takes_over_only_when_the_first_one_ends()
    {
        var ct = TestContext.Current.CancellationToken;
        var old = InstanceLease.Open(LockFile);
        using var next = InstanceLease.Open(LockFile);
        Assert.False(next.IsActive);

        var activeWhilePreparing = true;
        var takeOver = next.TakeOverAsync(() => activeWhilePreparing = next.IsActive, Poll, ct);
        await Task.Delay(100, ct);
        Assert.False(next.IsActive);

        old.Dispose();
        await takeOver.WaitAsync(Limit, ct);
        Assert.True(next.IsActive);
        Assert.False(activeWhilePreparing);

        using var third = InstanceLease.Open(LockFile);
        Assert.False(third.IsActive);
    }

    [Fact]
    public void A_lock_file_that_cannot_be_opened_does_not_leave_the_instance_on_standby()
    {
        using var lease = InstanceLease.Open(Path.Combine(_dir, "missing", "instance.lock"));
        Assert.True(lease.IsActive);
        Assert.NotNull(lease.Problem);
    }

    [Fact]
    public async Task Commands_and_scheduled_tasks_wait_on_standby()
    {
        var ct = TestContext.Current.CancellationToken;
        var old = InstanceLease.Open(LockFile);
        using var next = InstanceLease.Open(LockFile);
        var probe = new Probe();
        await using var services = new ServiceCollection().AddSingleton(probe).AddScheduledTask<ProbeTask>().BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var queue = new CommandQueue(scopes, new NullEventHub(), NullLogger<CommandQueue>.Instance, next);
        using var runner = new ScheduledTaskRunner(scopes, services.GetServices<ScheduledTaskRegistration>(), new NullEventHub(),
            NullLogger<ScheduledTaskRunner>.Instance, next);
        var commandRan = new TaskCompletionSource();
        await queue.StartAsync(ct);
        await runner.StartAsync(ct);
        try
        {
            queue.Enqueue("Probe", (_, _) =>
            {
                commandRan.SetResult();
                return Task.FromResult<string?>(null);
            });
            await Task.Delay(200, ct);
            Assert.False(commandRan.Task.IsCompleted);
            Assert.False(probe.Ran.Task.IsCompleted);

            old.Dispose();
            await next.TakeOverAsync(() => { }, Poll, ct);
            await commandRan.Task.WaitAsync(Limit, ct);
            await probe.Ran.Task.WaitAsync(Limit, ct);
        }
        finally
        {
            await runner.StopAsync(CancellationToken.None);
            await queue.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task The_handover_forgets_cached_settings_and_warns_about_a_waiting_restore()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new KrakarrPaths { ConfigDirectory = _dir, DefaultDownloadDirectory = _dir };
        await File.WriteAllTextAsync(paths.PendingRestoreFile, "", ct);
        var old = InstanceLease.Open(paths.InstanceLockFile);
        using var next = InstanceLease.Open(paths.InstanceLockFile);
        var settings = new SettingsCache();
        settings.Set("section", "stale");
        var log = new WarningLog();
        using var handover = new InstanceHandover(next, settings, paths, log);
        await handover.StartAsync(ct);
        await Task.Delay(100, ct);
        Assert.True(settings.TryGet("section", out _));

        old.Dispose();
        await handover.ExecuteTask!.WaitAsync(Limit, ct);
        Assert.True(next.IsActive);
        Assert.False(settings.TryGet("section", out _));
        Assert.Contains("restore", Assert.Single(log.Warnings));
    }

    [Fact]
    public async Task The_handover_warns_when_the_lock_cannot_be_used()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new KrakarrPaths { ConfigDirectory = Path.Combine(_dir, "missing"), DefaultDownloadDirectory = _dir };
        using var lease = InstanceLease.Open(paths.InstanceLockFile);
        var log = new WarningLog();
        using var handover = new InstanceHandover(lease, new SettingsCache(), paths, log);
        await handover.StartAsync(ct);
        await handover.ExecuteTask!.WaitAsync(Limit, ct);
        Assert.Contains(paths.InstanceLockFile, Assert.Single(log.Warnings));
    }

    private sealed class WarningLog : ILogger<InstanceHandover>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class Probe
    {
        public TaskCompletionSource Ran { get; } = new();
    }

    private sealed class ProbeTask(Probe probe) : IScheduledTask
    {
        public string Name => "Probe";
        public TimeSpan Interval => TimeSpan.FromHours(1);
        public TimeSpan InitialDelay => TimeSpan.Zero;

        public Task ExecuteAsync(CancellationToken cancellationToken)
        {
            probe.Ran.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
