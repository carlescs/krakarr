using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Transcoding.Tests;

public sealed class ProgressRelayTests
{
    private sealed class RecordingHub : IEventHub
    {
        public List<(string Name, object? Payload)> Events { get; } = [];

        public Task PublishAsync(string eventName, object? payload, CancellationToken cancellationToken = default)
        {
            lock (Events) Events.Add((eventName, payload));
            return Task.CompletedTask;
        }

        public Task PublishToUserAsync(int userId, string eventName, object? payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public List<TranscodeProgressDto> Progress()
        {
            lock (Events) return Events.Where(e => e.Name == TranscodeEvents.Progress).Select(e => (TranscodeProgressDto)e.Payload!).ToList();
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Sends_the_progress_of_re_encodes_to_staff_whoever_queued_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = new RecordingHub();
        var clock = new ManualClock();
        var tasks = new BackgroundTasks(hub, clock, NullLogger<BackgroundTasks>.Instance);
        var relay = new TranscodeProgressRelay(tasks, hub, NullLogger<TranscodeProgressRelay>.Instance);
        await relay.StartAsync(ct);

        tasks.Queue(TranscodeRunner.TaskId(7), TranscodeRunner.TaskKind, "Re-encode Dune", "/movies/1", ownerId: 3);
        tasks.Queue("subtitles.sync.7", "subtitle", "Sync Dune", "/movies/1");
        tasks.Stage(TranscodeRunner.TaskId(7), "Reading the original");
        tasks.Stage(TranscodeRunner.TaskId(7), "Encoding to HEVC with libx265");
        clock.Now += TimeSpan.FromSeconds(2);
        tasks.Report(TranscodeRunner.TaskId(7), 12.5);
        tasks.Stage("subtitles.sync.7", "Syncing");

        Assert.Equal(
            [
                new TranscodeProgressDto(7, "Reading the original", null, null),
                new TranscodeProgressDto(7, "Encoding to HEVC with libx265", null, null),
                new TranscodeProgressDto(7, "Encoding to HEVC with libx265", 12, null),
            ],
            hub.Progress());
        Assert.Equal(new TranscodeProgressDto(7, "Encoding to HEVC with libx265", 12, null), TranscodeProgressRelay.Progress(tasks, 7));
        Assert.Null(TranscodeProgressRelay.Progress(tasks, 8));

        await relay.StopAsync(ct);
        clock.Now += TimeSpan.FromSeconds(2);
        tasks.Report(TranscodeRunner.TaskId(7), 50);
        Assert.Equal(3, hub.Progress().Count);

        tasks.Complete(TranscodeRunner.TaskId(7), true, "Done");
        Assert.Null(TranscodeProgressRelay.Progress(tasks, 7));
    }
}
