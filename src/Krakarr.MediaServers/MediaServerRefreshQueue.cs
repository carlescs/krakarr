using Krakarr.Core.MediaServers;

namespace Krakarr.MediaServers;

/// <summary>
/// Collects library folders that changed and hands them out once they have been quiet for a while, so a season pack
/// (or a bulk delete) triggers one rescan per folder instead of one per file. Bounded: past <see cref="Capacity"/>
/// folders it stops listing them and asks for a full library refresh instead.
/// </summary>
public sealed class MediaServerRefreshQueue(TimeProvider time) : IMediaServerNotifier
{
    public const int Capacity = 200;
    /// <summary>A folder is refreshed once nothing in it changed for this long...</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10);
    /// <summary>...or at the latest this long after its first change, so a steady stream of changes still gets through.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)> _pending = new(StringComparer.Ordinal);
    private (DateTimeOffset First, DateTimeOffset Last)? _everything;

    public void PathChanged(string path)
    {
        if (MediaServerPaths.Normalize(path) is not { } folder) return;
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_everything is { } all)
            {
                _everything = (all.First, now);
                return;
            }

            // Already covered by a pending folder (the same one or a parent): push its deadline back.
            string? covering = null;
            foreach (var key in _pending.Keys)
            {
                if (MediaServerPaths.IsSameOrUnder(folder, key)) { covering = key; break; }
            }
            if (covering is not null)
            {
                _pending[covering] = (_pending[covering].First, now);
                return;
            }

            // Pending subfolders are covered by the new folder.
            var first = now;
            foreach (var key in _pending.Keys.Where(k => MediaServerPaths.IsSameOrUnder(k, folder)).ToList())
            {
                if (_pending[key].First < first) first = _pending[key].First;
                _pending.Remove(key);
            }

            if (_pending.Count >= Capacity)
            {
                first = _pending.Values.Aggregate(first, (min, e) => e.First < min ? e.First : min);
                _pending.Clear();
                _everything = (first, now);
                return;
            }

            _pending[folder] = (first, now);
        }
    }

    /// <summary>The folders whose wait is over (removed from the queue), or null when none is due.</summary>
    public MediaServerRefreshBatch? TakeDue()
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_everything is { } all)
            {
                if (!IsDue(all, now)) return null;
                _everything = null;
                return new([], true);
            }

            List<string>? due = null;
            foreach (var (folder, times) in _pending)
            {
                if (IsDue(times, now)) (due ??= []).Add(folder);
            }
            if (due is null) return null;
            foreach (var folder in due) _pending.Remove(folder);
            return new(due, false);
        }
    }

    public int PendingCount
    {
        get { lock (_lock) return _pending.Count; }
    }

    private static bool IsDue((DateTimeOffset First, DateTimeOffset Last) times, DateTimeOffset now) =>
        now - times.Last >= Quiet || now - times.First >= MaxWait;
}
