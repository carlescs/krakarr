using Krakarr.Core.Events;
using Krakarr.Core.Hosting;
using Krakarr.Core.Jobs;
using Microsoft.Extensions.DependencyInjection;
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
