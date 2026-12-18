using System.Collections.Concurrent;
using Krakarr.Core.Events;
using Microsoft.Extensions.Logging;

namespace Krakarr.Core.Jobs;

public enum BackgroundTaskState
{
    /// <summary>Queued behind other work.</summary>
    Waiting,
    Running,
    /// <summary>Cancel was asked for and the work is stopping.</summary>
    Cancelling,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>Long-running work shown in the tasks menu of the top bar, e.g. a subtitle sync.</summary>
/// <param name="Id">Stable id, unique across kinds (e.g. "subtitles.sync.12").</param>
/// <param name="Kind">What it is, for the UI's icon (e.g. "subtitle").</param>
/// <param name="Title">What is worked on, e.g. "Sync Dune (2021) · English".</param>
/// <param name="Link">SPA route of what it's about, if any.</param>
/// <param name="Message">What it's doing now while running; the outcome once finished.</param>
/// <param name="Percent">Progress of the current stage (0 to 100), null when unknown.</param>
/// <param name="RemainingSeconds">Estimated time left in the current stage, null until there is enough progress to tell.</param>
/// <param name="CanCancel">Whether it can be cancelled right now.</param>
public sealed record BackgroundTaskInfo(
    string Id,
    string Kind,
    string Title,
    string? Link,
    BackgroundTaskState State,
    string? Message,
    double? Percent,
    double? RemainingSeconds,
    DateTimeOffset Queued,
    DateTimeOffset? Started,
    DateTimeOffset? Finished,
    bool CanCancel)
{
    public bool IsFinished => Finished is not null;
}

/// <summary>Who is looking at the tasks: a task is shown to the user who started it; tasks nobody started (automatic work) to staff.</summary>
public sealed record BackgroundTaskViewer(int? UserId, bool IsStaff)
{
    public bool CanSee(int? ownerId) => ownerId is { } owner ? owner == UserId : IsStaff;
}

/// <summary>Payload of <see cref="EventNames.BackgroundTaskProgress"/>: new progress and message of the task <paramref name="Id"/>.</summary>
public sealed record BackgroundTaskProgress(string Id, double? Percent, string? Message, double? RemainingSeconds = null);

/// <summary>
/// Long-running work waiting, running or recently finished, for the tasks menu in the top bar. A task started by a user
/// (<c>ownerId</c>) is only listed for, cancelled by and pushed to that user; one nobody started (automatic work) is
/// shared by staff (see <see cref="BackgroundTaskViewer"/>). The work
/// itself runs wherever it likes (the command queue, a scheduled task); it reports here with <see cref="Queue"/>,
/// <see cref="Stage"/>, <see cref="Report"/> and <see cref="Complete"/>, and watches the token <see cref="Queue"/> returns
/// for <see cref="Cancel"/>. Finished tasks stay for <see cref="KeepFinished"/> (at most <see cref="MaxFinished"/>) so the
/// outcome can be seen, unless dismissed. The list changing publishes <see cref="EventNames.BackgroundTasksUpdated"/>;
/// progress in between goes out as <see cref="EventNames.BackgroundTaskProgress"/>, at most a few times a second per task.
/// Everything is in memory and bounded by <see cref="MaxTracked"/>.
/// </summary>
public sealed class BackgroundTasks(IEventHub eventHub, TimeProvider time, ILogger<BackgroundTasks> logger)
{
    /// <summary>Tasks tracked at once; more still run, just not shown.</summary>
    public const int MaxTracked = 200;

    /// <summary>Finished tasks kept to show their outcome; older ones are dropped first.</summary>
    public const int MaxFinished = 50;

    public static readonly TimeSpan KeepFinished = TimeSpan.FromHours(1);

    public const string CancelledMessage = "Cancelled before it finished";
    public const string CancellingMessage = "Cancelling…";

    private static readonly TimeSpan MinPublishInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>No estimate before the stage has run this long and got this far: early rates are mostly start-up cost.</summary>
    private static readonly TimeSpan MinElapsedForEstimate = TimeSpan.FromSeconds(3);
    private const double MinPercentForEstimate = 1;

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    /// <summary>Everything tracked, whoever started it, oldest first.</summary>
    public IReadOnlyList<BackgroundTaskInfo> Current => List(_ => true);

    /// <summary>
    /// Raised whenever a task's progress or stage goes out as <see cref="EventNames.BackgroundTaskProgress"/> (as often, and
    /// whoever started the task), so a module can relay its own tasks' progress to everyone who follows that work (e.g. the
    /// re-encoding queue, which staff watch whoever queued the job). Runs on the reporting thread: handlers must be quick and
    /// must not throw.
    /// </summary>
    public event Action<BackgroundTaskProgress>? ProgressChanged;

    /// <summary>The task <paramref name="id"/>, whoever started it; null when it isn't tracked.</summary>
    public BackgroundTaskInfo? Find(string id) => _entries.TryGetValue(id, out var entry) ? entry.Snapshot() : null;

    /// <summary>What <paramref name="viewer"/> may see, oldest first.</summary>
    public IReadOnlyList<BackgroundTaskInfo> For(BackgroundTaskViewer viewer) => List(e => viewer.CanSee(e.OwnerId));

    private List<BackgroundTaskInfo> List(Func<Entry, bool> filter)
    {
        Prune();
        return _entries.Values.Where(filter).Select(e => e.Snapshot()).OrderBy(t => t.Queued).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Shows a task as waiting. Does nothing when it's already waiting or running (a queued task that starts); replaces
    /// the outcome of an earlier run with the same id. Returns the token <see cref="Cancel"/> trips for this run
    /// (<see cref="CancellationToken.None"/> when it isn't tracked). <paramref name="ownerId"/> is the user who started it,
    /// null for automatic work.
    /// </summary>
    public CancellationToken Queue(string id, string kind, string title, string? link, int? ownerId = null, bool cancellable = true)
    {
        Prune();
        var entry = new Entry(id, kind, title, link, ownerId, cancellable, time.GetUtcNow());
        if (_entries.TryGetValue(id, out var existing))
        {
            if (!existing.IsFinished) return existing.Token;
            if (!_entries.TryUpdate(id, entry, existing)) return CancellationToken.None;
        }
        else if (_entries.Count >= MaxTracked || !_entries.TryAdd(id, entry))
        {
            return CancellationToken.None;
        }

        Publish(entry, EventNames.BackgroundTasksUpdated, null);
        return entry.Token;
    }

    /// <summary>
    /// Cancels a waiting or running task. A waiting one is finished as cancelled at once; a running one shows
    /// <see cref="CancellingMessage"/> until the work stops and calls <see cref="Complete"/>. False when there is nothing
    /// to cancel, or <paramref name="viewer"/> (when given) may not see it.
    /// </summary>
    public bool Cancel(string id, BackgroundTaskViewer? viewer = null)
    {
        if (!_entries.TryGetValue(id, out var entry) || viewer?.CanSee(entry.OwnerId) == false) return false;
        lock (entry.Sync)
        {
            if (!entry.Cancellable || entry.Finished is not null || entry.CancelRequested) return false;
            entry.CancelRequested = true;
            if (entry.Started is null)
            {
                entry.Finished = time.GetUtcNow();
                entry.Outcome = BackgroundTaskState.Cancelled;
                entry.Message = CancelledMessage;
            }
            else
            {
                entry.Message = CancellingMessage;
                entry.Percent = null;
                entry.RemainingSeconds = null;
            }
        }

        entry.CancelWork();
        Publish(entry, EventNames.BackgroundTasksUpdated, null);
        return true;
    }

    /// <summary>Moves a task to a new stage with unknown progress; stages report their own progress with <see cref="Report"/>.</summary>
    public void Stage(string id, string stage)
    {
        if (!_entries.TryGetValue(id, out var entry)) return;
        bool started;
        lock (entry.Sync)
        {
            if (entry.Finished is not null || entry.CancelRequested) return;
            started = entry.Started is null;
            var now = time.GetUtcNow();
            entry.Started ??= now;
            entry.Message = stage;
            entry.Percent = null;
            entry.RemainingSeconds = null;
            entry.StageStarted = entry.LastPublished = now;
        }

        // Waiting → running changes what the list shows (state, cancel); later stages only change the message.
        var progress = new BackgroundTaskProgress(id, null, stage);
        if (started) Publish(entry, EventNames.BackgroundTasksUpdated, null);
        else Publish(entry, EventNames.BackgroundTaskProgress, progress);
        RaiseProgress(progress);
    }

    /// <summary>Progress of the current stage. Published when the whole percent changes, at most every <see cref="MinPublishInterval"/>.</summary>
    public void Report(string id, double percent)
    {
        if (!_entries.TryGetValue(id, out var entry)) return;
        percent = Math.Clamp(percent, 0, 100);
        BackgroundTaskProgress update;
        lock (entry.Sync)
        {
            if (entry.Started is null || entry.Finished is not null || entry.CancelRequested) return;
            var now = time.GetUtcNow();
            // Both are clamped to 0–100, so truncating to int floors them.
            var changed = entry.Percent is not { } last || (int)last != (int)percent;
            entry.Percent = percent;
            entry.RemainingSeconds = Estimate(now - entry.StageStarted, percent);
            if (!changed || now - entry.LastPublished < MinPublishInterval) return;
            entry.LastPublished = now;
            update = new BackgroundTaskProgress(id, Math.Floor(percent), entry.Message, entry.RemainingSeconds);
        }

        Publish(entry, EventNames.BackgroundTaskProgress, update);
        RaiseProgress(update);
    }

    private void RaiseProgress(BackgroundTaskProgress progress)
    {
        try
        {
            ProgressChanged?.Invoke(progress);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "A progress handler failed for {Task}", progress.Id);
        }
    }

    /// <summary>
    /// Seconds left in a stage that took <paramref name="elapsed"/> to reach <paramref name="percent"/>, assuming it keeps
    /// the same pace. Null too early to tell.
    /// </summary>
    public static double? Estimate(TimeSpan elapsed, double percent)
    {
        if (percent >= 100) return 0;
        if (percent < MinPercentForEstimate || elapsed < MinElapsedForEstimate) return null;
        return Math.Ceiling(elapsed.TotalSeconds * (100 - percent) / percent);
    }

    /// <summary>
    /// Records the outcome, which stays for <see cref="KeepFinished"/> or until dismissed. <paramref name="link"/>, when
    /// given, replaces the task's link (e.g. a job's place in a history rather than in a queue).
    /// </summary>
    public void Complete(string id, bool success, string message, bool cancelled = false, string? link = null)
    {
        if (!_entries.TryGetValue(id, out var entry)) return;
        lock (entry.Sync)
        {
            if (entry.Finished is not null) return;
            entry.Finished = time.GetUtcNow();
            entry.Outcome = (cancelled, success) switch
            {
                (true, _) => BackgroundTaskState.Cancelled,
                (_, true) => BackgroundTaskState.Succeeded,
                _ => BackgroundTaskState.Failed,
            };
            entry.Message = message;
            if (link is not null) entry.Link = link;
            entry.Percent = success && !cancelled ? 100 : entry.Percent;
            entry.RemainingSeconds = null;
        }

        Prune();
        Publish(entry, EventNames.BackgroundTasksUpdated, null);
    }

    /// <summary>Stops showing a task that ended without an outcome (e.g. what it worked on is gone). Keeps finished ones.</summary>
    public void Finish(string id)
    {
        if (_entries.TryGetValue(id, out var entry) && !entry.IsFinished
            && _entries.TryRemove(new KeyValuePair<string, Entry>(id, entry)))
            Publish(entry, EventNames.BackgroundTasksUpdated, null);
    }

    /// <summary>
    /// Hides a finished task. False when there is none, it is still going (cancel it instead), or
    /// <paramref name="viewer"/> (when given) may not see it.
    /// </summary>
    public bool Dismiss(string id, BackgroundTaskViewer? viewer = null)
    {
        if (!_entries.TryGetValue(id, out var entry) || viewer?.CanSee(entry.OwnerId) == false || !entry.IsFinished
            || !_entries.TryRemove(new KeyValuePair<string, Entry>(id, entry))) return false;
        Publish(entry, EventNames.BackgroundTasksUpdated, null);
        return true;
    }

    /// <summary>Hides every finished task (that <paramref name="viewer"/> may see, when given); returns how many.</summary>
    public int DismissFinished(BackgroundTaskViewer? viewer = null)
    {
        var removed = 0;
        foreach (var entry in _entries.Values.Where(e => e.IsFinished && viewer?.CanSee(e.OwnerId) != false))
        {
            if (!_entries.TryRemove(new KeyValuePair<string, Entry>(entry.Id, entry))) continue;
            removed++;
            Publish(entry, EventNames.BackgroundTasksUpdated, null);
        }

        return removed;
    }

    /// <summary>Drops finished tasks older than <see cref="KeepFinished"/>, and the oldest beyond <see cref="MaxFinished"/>.</summary>
    private void Prune()
    {
        var cutoff = time.GetUtcNow() - KeepFinished;
        var finished = _entries.Values.Select(e => (Entry: e, At: e.FinishedAt)).Where(x => x.At is not null)
            .OrderByDescending(x => x.At).ToList();
        for (var i = 0; i < finished.Count; i++)
        {
            var (entry, at) = finished[i];
            if (i >= MaxFinished || at < cutoff) _entries.TryRemove(new KeyValuePair<string, Entry>(entry.Id, entry));
        }
    }

    /// <summary>
    /// Tells whoever may see <paramref name="entry"/>: its owner, or staff for automatic work (the hub sends events not
    /// marked public to staff only). Fire and forget: progress comes from tools' output callbacks, which must not wait
    /// on SignalR.
    /// </summary>
    private void Publish(Entry entry, string eventName, object? payload)
    {
        _ = PublishCoreAsync(entry.OwnerId, eventName, payload);
    }

    private async Task PublishCoreAsync(int? ownerId, string eventName, object? payload)
    {
        try
        {
            await (ownerId is { } owner
                ? eventHub.PublishToUserAsync(owner, eventName, payload)
                : eventHub.PublishAsync(eventName, payload));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not publish {Event}", eventName);
        }
    }

    private sealed class Entry(string id, string kind, string title, string? link, int? ownerId, bool cancellable, DateTimeOffset queued)
    {
        public string Id => id;
        public int? OwnerId => ownerId;
        public bool Cancellable => cancellable;
        public string? Link { get; set; } = link;
        public DateTimeOffset? Started { get; set; }
        public DateTimeOffset? Finished { get; set; }
        public BackgroundTaskState Outcome { get; set; }
        public string? Message { get; set; }
        public bool CancelRequested { get; set; }
        public double? Percent { get; set; }
        public double? RemainingSeconds { get; set; }
        public DateTimeOffset StageStarted { get; set; }
        public DateTimeOffset LastPublished { get; set; }

        /// <summary>Guards the mutable state above; held only for short reads and updates.</summary>
        public Lock Sync { get; } = new();

        // Not disposed: without CancelAfter it holds no timer, and dropping it is enough.
        private readonly CancellationTokenSource _cancellation = new();
        public CancellationToken Token => _cancellation.Token;
        public void CancelWork() => _cancellation.Cancel();

        public DateTimeOffset? FinishedAt
        {
            get { lock (Sync) return Finished; }
        }

        public bool IsFinished => FinishedAt is not null;

        public BackgroundTaskInfo Snapshot()
        {
            lock (Sync)
            {
                var state = this switch
                {
                    { Finished: not null } => Outcome,
                    { CancelRequested: true } => BackgroundTaskState.Cancelling,
                    { Started: null } => BackgroundTaskState.Waiting,
                    _ => BackgroundTaskState.Running,
                };
                var canCancel = cancellable && state is BackgroundTaskState.Waiting or BackgroundTaskState.Running;
                return new BackgroundTaskInfo(id, kind, title, Link, state, Message, Percent is { } p ? Math.Floor(p) : null, RemainingSeconds,
                    queued, Started, Finished, canCancel);
            }
        }
    }
}
