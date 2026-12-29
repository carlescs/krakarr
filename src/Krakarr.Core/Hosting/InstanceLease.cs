namespace Krakarr.Core.Hosting;

/// <summary>
/// Makes sure only one Krakarr works on a config directory at a time. During a rolling update two containers overlap:
/// the new one finds the lock taken and starts on standby (it serves the UI and API, and passes its health check) while
/// background work, such as downloads, scheduled tasks and re-encoding, waits until the old one has exited.
/// The lock belongs to the operating system (flock), so it is freed however the process ends, even when it is killed.
/// </summary>
public sealed class InstanceLease : IDisposable
{
    private readonly string _path;
    private readonly TaskCompletionSource _active = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FileStream? _lock;

    private InstanceLease(string path) => _path = path;

    /// <summary>True when this instance does the background work; false while another one still does.</summary>
    public bool IsActive => _active.Task.IsCompletedSuccessfully;

    /// <summary>Why the lock could not be used, or null. The instance is then active, as if it were the only one.</summary>
    public string? Problem { get; private set; }

    /// <summary>Takes the lock if it's free; otherwise the instance is on standby until <see cref="TakeOverAsync"/> gets it.</summary>
    public static InstanceLease Open(string path)
    {
        var lease = new InstanceLease(path);
        if (lease.TryLock()) lease._active.SetResult();
        return lease;
    }

    /// <summary>
    /// Waits for the other instance to exit, runs <paramref name="prepare"/> and lets the background work start.
    /// Returns at once when this instance is already active.
    /// </summary>
    public async Task TakeOverAsync(Action prepare, TimeSpan poll, CancellationToken ct)
    {
        if (IsActive) return;
        while (!TryLock()) await Task.Delay(poll, ct);
        prepare();
        _active.TrySetResult();
    }

    /// <summary>Completes once this instance does the background work: at once, unless it started on standby.</summary>
    public Task WhenActiveAsync(CancellationToken ct = default) => _active.Task.WaitAsync(ct);

    private bool TryLock()
    {
        try
        {
            _lock = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException ex) when (IsTaken(ex))
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not a second instance: a folder that can't be written to must not keep Krakarr on standby for ever.
            Problem = ex.Message;
            return true;
        }
    }

    /// <summary>EWOULDBLOCK on Linux (11) and macOS (35); a sharing or lock violation on Windows.</summary>
    private static bool IsTaken(IOException ex)
    {
        if (OperatingSystem.IsWindows()) return (ex.HResult & 0xFFFF) is 32 or 33;
        return ex.HResult == (OperatingSystem.IsMacOS() ? 35 : 11);
    }

    public void Dispose() => _lock?.Dispose();
}
