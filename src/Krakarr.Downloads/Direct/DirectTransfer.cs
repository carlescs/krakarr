using System.Buffers;
using System.Net;
using Krakarr.Core.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Krakarr.Downloads.Direct;

/// <summary>
/// Fetches one file, over as many connections as its <see cref="DirectDownloadState"/> allows. The file is cut in ranges;
/// each worker takes one, and a worker that runs out of work takes over half of the largest range left, so a slow
/// connection doesn't hold up the end. Progress is stored only after the data is on disk, so a run can stop at any
/// moment (pause, crash, power cut) and the next one goes on from there.
/// </summary>
public sealed class DirectTransfer(
    DirectSource source,
    DirectDownloadState state,
    string folder,
    string partPath,
    DirectTransferOptions options,
    DirectRateLimiter limiter,
    Func<string, CancellationToken, Task> save,
    Func<string, long?> freeSpace,
    ILogger logger)
{
    /// <summary>Small enough for 16 connections times several downloads on a small server.</summary>
    private const int BufferSize = 64 * 1024;
    private const int MaxRestarts = 4;
    /// <summary>Tries before a refusal (not found, forbidden…) is final: servers that limit connections answer that way too.</summary>
    private const int MaxRefusals = 3;
    /// <summary>Left free on the disk, so a download never fills it to the last byte.</summary>
    private const long SpaceMargin = 64L * 1024 * 1024;

    /// <summary>Guards the segments and the worker counts.</summary>
    private readonly Lock _gate = new();
    private SafeFileHandle? _file;
    private long _received;
    private int _workers;
    private int _retired;
    private bool _refused;
    private volatile string _phase = "Starting";
    private volatile string? _problem;
    private TimeSpan _regrowDelay;
    private DateTime _regrowAt;

    /// <summary>Bytes received in this run.</summary>
    public long Received => Interlocked.Read(ref _received);

    public int Connections
    {
        get { lock (_gate) return _workers; }
    }

    public string Phase => _phase;

    /// <summary>Why the last request failed, while it is being tried again.</summary>
    public string? Problem => _problem;

    public T Read<T>(Func<DirectDownloadState, T> read)
    {
        lock (_gate) return read(state);
    }

    /// <summary>Runs until the file is complete and returns where it is.</summary>
    /// <exception cref="DirectDownloadException">The download can't go on, or not now.</exception>
    public async Task<string> RunAsync(CancellationToken ct)
    {
        if (FinishedEarlier() is { } done) return done;

        var restarts = 0;
        while (true)
        {
            try
            {
                if (!state.Probed) await ProbeAsync(ct);
                // A server that keeps mixing up ranges may still deliver the file in one go.
                await DownloadAsync(restarts < 2 ? state.Connections : 1, ct);
                await VerifyAsync(ct);
                return await FinishAsync(ct);
            }
            catch (DirectDownloadException ex) when (ex.Kind == DirectFailure.Changed)
            {
                lock (_gate) state.Reset();
                DeletePart();
                await SaveAsync(ct);
                if (++restarts > MaxRestarts) throw new DirectDownloadException(DirectFailure.Fatal, $"{ex.Message}. Gave up after starting over {MaxRestarts} times.", ex);
                logger.LogWarning("{Name}: {Problem}, starting over", state.FileName, ex.Message);
            }
        }
    }

    /// <summary>The finished file, when a previous run moved it into place but stopped before that was stored.</summary>
    private string? FinishedEarlier()
    {
        if (state.FinishingAs is not { } name || File.Exists(partPath)) return null;
        var file = new FileInfo(Path.Combine(folder, name));
        return file.Exists && file.Length == state.Length ? file.FullName : null;
    }

    private void DeletePart()
    {
        if (File.Exists(partPath)) File.Delete(partPath);
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        for (var failures = 0; ;)
        {
            try
            {
                var info = await source.ProbeAsync(ct);
                lock (_gate) Apply(state, info);
                _problem = null;
                await SaveAsync(ct);
                return;
            }
            catch (DirectDownloadException ex) when (ex.Kind is DirectFailure.Transient or DirectFailure.Refused)
            {
                _problem = ex.Message;
                if (++failures >= (ex.Kind == DirectFailure.Refused ? MaxRefusals : options.MaxFailures)) throw;
                await BackOffAsync(failures, ex, ct);
            }
        }
    }

    public static void Apply(DirectDownloadState state, DirectFileInfo info)
    {
        state.Probed = true;
        state.Length = info.Length;
        state.Ranges = info.Ranges;
        state.ETag = info.ETag;
        state.LastModified = info.LastModified;
        if (!state.KeepFileName) state.FileName = info.FileName;
    }

    private async Task DownloadAsync(int connections, CancellationToken ct)
    {
        Prepare(connections);
        _phase = "Downloading";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = new List<Task>();
        var checkpoint = Task.Delay(options.CheckpointInterval, stop.Token);
        (_regrowDelay, _regrowAt) = (options.RegrowDelay, DateTime.UtcNow + options.RegrowDelay);
        try
        {
            for (var i = 0; i < (state.Ranges ? connections : 1); i++) workers.Add(StartWorker(stop.Token));
            while (workers.Count > 0)
            {
                var finished = await Task.WhenAny([.. workers, checkpoint]);
                if (finished != checkpoint)
                {
                    workers.Remove(finished);
                    await finished;
                    continue;
                }

                await checkpoint; // throws when cancelled
                await CheckpointAsync(stop.Token);
                if (state.Length is null && freeSpace(folder) < SpaceMargin) throw new DirectDownloadException(DirectFailure.Fatal, "The disk is full");
                workers.AddRange(Regrow(stop.Token));
                checkpoint = Task.Delay(options.CheckpointInterval, stop.Token);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await CloseAsync();
        }
    }

    /// <summary>Now and then replaces the connections that were given up, less often when the server keeps refusing them.</summary>
    private List<Task> Regrow(CancellationToken ct)
    {
        if (DateTime.UtcNow < _regrowAt) return [];
        var (count, refused) = TakeRetired();
        if (refused) _regrowDelay *= 2;
        _regrowAt = DateTime.UtcNow + _regrowDelay;
        return Enumerable.Range(0, count).Select(_ => StartWorker(ct)).ToList();
    }

    /// <summary>Opens the partial file, checks that it holds what the state says and that the rest fits, and plans the ranges.</summary>
    private void Prepare(int connections)
    {
        lock (_gate)
        {
            _workers = _retired = 0;
            _refused = false;
            foreach (var s in state.Segments) s.Busy = false;
            state.FinishingAs = null;

            Directory.CreateDirectory(folder);
            var part = new FileInfo(partPath);
            var needed = state.Segments.Where(s => s.Position > s.Start).Select(s => s.Position).DefaultIfEmpty(0).Max();
            if (!state.Ranges || (part.Exists ? part.Length : 0) < needed) state.Segments = []; // can't resume, or the partial file is gone

            if (state.Length - state.Downloaded is > 0 and var wanted && freeSpace(folder) is { } free && wanted + SpaceMargin > free)
            {
                throw new DirectDownloadException(DirectFailure.Fatal, $"Not enough disk space: {Sizes.Format(wanted)} to go, {Sizes.Format(free)} free");
            }

            if (state.Segments.Count == 0) state.Segments = Plan(state.Length, state.Ranges ? connections : 1);
            state.Compact();
            _file = File.OpenHandle(partPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
        }
    }

    private List<DirectSegment> Plan(long? length, int connections)
    {
        if (length is not { } total) return [new DirectSegment { End = long.MaxValue }];
        if (total == 0) return [];
        var parts = (int)Math.Clamp(total / Math.Max(1, options.MinSegmentBytes), 1, connections);
        return Enumerable.Range(0, parts)
            .Select(i => (Start: total / parts * i, End: i == parts - 1 ? total : total / parts * (i + 1)))
            .Select(r => new DirectSegment { Start = r.Start, Position = r.Start, End = r.End })
            .ToList();
    }

    private Task StartWorker(CancellationToken ct)
    {
        lock (_gate) _workers++;
        return Task.Run(() => WorkAsync(ct), CancellationToken.None);
    }

    /// <summary>One connection: takes ranges until none are left, or it isn't welcome while others are.</summary>
    private async Task WorkAsync(CancellationToken ct)
    {
        var failures = 0;
        while (Claim() is { } segment)
        {
            var before = segment.Position;
            try
            {
                await FetchAsync(segment, ct);
                failures = 0;
                _problem = null;
                Release(segment);
            }
            catch (DirectDownloadException ex) when (ex.Kind is DirectFailure.Transient or DirectFailure.Refused)
            {
                failures = segment.Position > before ? 1 : failures + 1;
                if (Retires(segment, failures, ex)) return;

                _problem = ex.Message;
                if (failures >= MaxFailuresOf(ex)) throw;
                await BackOffAsync(failures, ex, ct);
            }
        }
    }

    private int MaxFailuresOf(DirectDownloadException ex) => ex.Kind == DirectFailure.Refused ? MaxRefusals : options.MaxFailures;

    /// <summary>
    /// Gives the range back after a failure. True when the worker should end: many servers cap connections per client, by
    /// refusing or dropping the extra ones, so the work is left to the others.
    /// </summary>
    private bool Retires(DirectSegment segment, int failures, DirectDownloadException ex)
    {
        var refused = ex.ServerBusy || ex.Kind == DirectFailure.Refused;
        if (!Release(segment, retire: refused || failures > 1, refused)) return false;
        logger.LogInformation("{Name}: using one connection less ({Problem})", state.FileName, ex.Message);
        return true;
    }

    /// <summary>A range nobody works on, or half of the largest one somebody does. Without any, the worker is done.</summary>
    private DirectSegment? Claim()
    {
        lock (_gate)
        {
            DirectSegment? largest = null;
            foreach (var s in state.Segments)
            {
                if (s.IsDone) continue;
                if (!s.Busy)
                {
                    s.Busy = true;
                    return s;
                }

                if (largest is null || s.Remaining > largest.Remaining) largest = s;
            }

            // The half starts well past the bytes the other worker is writing now (MinSegmentBytes is much larger than its buffer).
            if (largest is null || state.Length is null || largest.Remaining < 2 * Math.Max(options.MinSegmentBytes, 2 * BufferSize))
            {
                _workers--;
                return null;
            }

            var middle = largest.Position + largest.Remaining / 2;
            var half = new DirectSegment { Start = middle, Position = middle, End = largest.End, Busy = true };
            largest.End = middle;
            state.Segments.Add(half);
            state.Compact();
            return half;
        }
    }

    /// <summary>Gives the range back. With <paramref name="retire"/>, true when other workers remain to take it, and this one should stop.</summary>
    private bool Release(DirectSegment segment, bool retire = false, bool refused = false)
    {
        lock (_gate)
        {
            segment.Busy = false;
            if (!retire || _workers <= 1) return false;
            _workers--;
            _retired++;
            _refused |= refused;
            return true;
        }
    }

    /// <summary>
    /// How many given-up connections to open again: all of them after a network problem, one at a time when the server
    /// itself turned them away.
    /// </summary>
    private (int Count, bool Refused) TakeRetired()
    {
        lock (_gate)
        {
            var (count, refused) = (_refused ? Math.Min(_retired, 1) : _retired, _refused && _retired > 0);
            _retired -= count;
            if (_retired == 0) _refused = false;
            return (count, refused);
        }
    }

    private async Task FetchAsync(DirectSegment segment, CancellationToken ct)
    {
        long position, end;
        lock (_gate)
        {
            if (!state.Ranges) segment.Position = segment.Start; // the server only sends the whole file: from the top again
            (position, end) = (segment.Position, segment.End);
        }

        using var response = await source.OpenAsync(state.Ranges ? position : null, state.Ranges ? end - 1 : null, state, ct);
        Check(response, position);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await using var body = await ReadAsync(() => new ValueTask<Stream>(response.Content.ReadAsStreamAsync(idle.Token)), idle, ct);
            while (true)
            {
                int wanted;
                var most = limiter.BytesPerSecond is > 0 and var rate ? Math.Clamp(rate / 4, 1024, BufferSize) : BufferSize;
                lock (_gate) wanted = (int)Math.Min(most, segment.End - position); // the end moves when another worker takes half
                if (wanted <= 0) return;

                var read = await ReadAsync(() => body.ReadAsync(buffer.AsMemory(0, wanted), idle.Token), idle, ct);
                if (read == 0)
                {
                    if (state.Length is not null) throw new DirectDownloadException(DirectFailure.Transient, "The server closed the connection early");
                    lock (_gate)
                    {
                        segment.End = position;
                        state.Length = position;
                    }

                    return;
                }

                await WriteAsync(buffer.AsMemory(0, read), position, ct);
                position += read;
                lock (_gate) segment.Position = position;
                Interlocked.Add(ref _received, read);
                _problem = null;
                await limiter.WaitAsync(read, ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Makes sure the response is the asked part of the same file, before any of it is written over good data.</summary>
    private void Check(HttpResponseMessage response, long position)
    {
        var tag = DirectSource.StrongETag(response);
        if (state.ETag is not null && tag is not null && tag != state.ETag) throw Changed();

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (!state.Ranges || range?.From != position || (range.HasLength && range.Length != state.Length)) throw Changed();
            return;
        }

        // The whole file, although a part was asked for: only useful to a single connection that starts at the top.
        if (response.Content.Headers.ContentLength is { } length && state.Length is { } known && length != known) throw Changed();
        if (!state.Ranges) return;
        lock (_gate)
        {
            if (position != 0 || state.Segments.Count != 1) throw Changed();
            state.Ranges = false;
        }
    }

    private static DirectDownloadException Changed() => new(DirectFailure.Changed, "The file on the server has changed");

    /// <summary>Waits for the network, at most <see cref="DirectTransferOptions.IdleTimeout"/>; its failures are worth another try.</summary>
    private async ValueTask<T> ReadAsync<T>(Func<ValueTask<T>> read, CancellationTokenSource idle, CancellationToken ct)
    {
        idle.CancelAfter(options.IdleTimeout);
        try
        {
            var result = await read();
            idle.CancelAfter(Timeout.InfiniteTimeSpan); // writing and the speed limit take their own time
            return result;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DirectDownloadException(DirectFailure.Transient, "The server stopped sending data", ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new DirectDownloadException(DirectFailure.Transient, $"The connection was lost: {PublicError.Describe(ex)}", ex);
        }
    }

    private async ValueTask WriteAsync(ReadOnlyMemory<byte> data, long position, CancellationToken ct)
    {
        try
        {
            await RandomAccess.WriteAsync(_file!, data, position, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DirectDownloadException(DirectFailure.Fatal, $"Could not write to the download folder: {PublicError.Describe(ex)}", ex);
        }
    }

    private Task BackOffAsync(int failures, DirectDownloadException ex, CancellationToken ct)
    {
        var wait = options.RetryDelay * Math.Pow(2, Math.Min(failures - 1, 6));
        if (ex.RetryAfter is { } asked && asked > wait)
        {
            if (asked > options.ResponseTimeout) throw ex; // too long to keep others waiting: let the engine come back later
            wait = asked;
        }

        return Task.Delay(wait * (1 + Random.Shared.NextDouble() / 4), ct); // spread out, so connections don't return all at once
    }

    /// <summary>Stores the progress. What is stored was written before the flush, so it survives a power cut.</summary>
    private async Task CheckpointAsync(CancellationToken ct)
    {
        string json;
        lock (_gate) json = state.Serialize();
        if (_file is { IsClosed: false } file) await Task.Run(() => RandomAccess.FlushToDisk(file), CancellationToken.None);
        await save(json, ct);
    }

    private Task SaveAsync(CancellationToken ct)
    {
        string json;
        lock (_gate) json = state.Serialize();
        return save(json, ct);
    }

    private async Task CloseAsync()
    {
        try
        {
            await CheckpointAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not store the progress of {Name}", state.FileName);
        }
        finally
        {
            _file?.Dispose();
            _file = null;
        }
    }

    private async Task VerifyAsync(CancellationToken ct)
    {
        // Left over from an earlier, longer version of the file when the server only sends whole files.
        using (var file = File.OpenHandle(partPath, FileMode.Open, FileAccess.ReadWrite))
        {
            var length = state.Length ?? 0;
            if (RandomAccess.GetLength(file) > length) RandomAccess.SetLength(file, length);
            if (RandomAccess.GetLength(file) != length || state.Downloaded != length) throw new DirectDownloadException(DirectFailure.Changed, "The downloaded file is incomplete");
        }

        if (state.Checksum is not { } checksum) return;
        _phase = "Verifying";
        if (await DirectChecksum.MatchesAsync(partPath, checksum, ct)) return;

        // Keeping damaged data would fail the same way on the next try.
        lock (_gate) state.Reset();
        DeletePart();
        await SaveAsync(ct);
        throw new DirectDownloadException(DirectFailure.Fatal, "The downloaded file doesn't match the checksum. Resume to download it again.");
    }

    /// <summary>Gives the file its real name, next to rather than over a file that already has it.</summary>
    private async Task<string> FinishAsync(CancellationToken ct)
    {
        for (var number = 1; ; number++)
        {
            var name = DirectFileName.Numbered(state.FileName, number);
            var destination = Path.Combine(folder, name);
            if (Path.Exists(destination)) continue;
            lock (_gate) state.FinishingAs = name;
            await SaveAsync(ct);
            try
            {
                File.Move(partPath, destination, overwrite: false);
                return destination;
            }
            catch (IOException) when (Path.Exists(destination) && File.Exists(partPath))
            {
                // Taken in the meantime, by another download for instance.
            }
        }
    }
}
