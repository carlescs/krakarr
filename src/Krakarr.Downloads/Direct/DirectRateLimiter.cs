namespace Krakarr.Downloads.Direct;

/// <summary>Shares one speed limit between every connection of every direct download.</summary>
public sealed class DirectRateLimiter(TimeProvider time)
{
    private readonly Lock _lock = new();
    private long _bytesPerSecond;
    private DateTimeOffset _next;

    /// <summary>0 = unlimited.</summary>
    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set => Interlocked.Exchange(ref _bytesPerSecond, Math.Max(0, value));
    }

    /// <summary>Waits until <paramref name="bytes"/> just received fit in the limit.</summary>
    public ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        var rate = BytesPerSecond;
        if (rate == 0) return ValueTask.CompletedTask;
        TimeSpan wait;
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (_next < now) _next = now;
            _next += TimeSpan.FromSeconds((double)bytes / rate);
            wait = _next - now;
        }

        return new ValueTask(Task.Delay(wait, time, ct));
    }
}
