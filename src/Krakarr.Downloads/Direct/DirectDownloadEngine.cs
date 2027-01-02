using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Health;
using Krakarr.Core.Hosting;
using Krakarr.Core.Http;
using Krakarr.Core.Logging;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Krakarr.Downloads.Direct;

/// <summary>A file to fetch over HTTP(S).</summary>
/// <param name="Connections">1 unless the user opted into several connections for this download.</param>
/// <param name="FileName">The user's name for the file; null takes the server's.</param>
/// <param name="Checksum">What the finished file must hash to (see <see cref="DirectChecksum"/>).</param>
public sealed record DirectDownloadRequest(string Url, int Connections = 1, string? FileName = null, string? Checksum = null)
{
    public const int MaxConnections = 16;
}

/// <summary>Adds direct downloads. Everything after that (pause, remove, files…) goes through <see cref="ITorrentEngine"/>, as for torrents.</summary>
public interface IDirectDownloads
{
    /// <exception cref="ArgumentException">The request is not valid.</exception>
    /// <exception cref="InvalidOperationException">The file can't be downloaded, or already is.</exception>
    Task<Download> AddAsync(DirectDownloadRequest request, AddTorrentOptions options, CancellationToken ct = default);
}

/// <summary>
/// Downloads files over HTTP(S), next to whichever torrent client is selected. It queues the downloads, runs a few at a
/// time (each a <see cref="DirectTransfer"/>), tries failed ones again and keeps their <see cref="Download"/> rows up to
/// date, so the importers treat a finished file like a finished torrent.
/// </summary>
public sealed class DirectDownloadEngine(
    IServiceScopeFactory scopeFactory,
    KrakarrPaths paths,
    SettingsCache settingsCache,
    DownloadStatusFeed statusFeed,
    IHttpClientFactory httpClients,
    IStorageProbe storage,
    TimeProvider time,
    ILogger<DirectDownloadEngine> logger,
    InstanceLease? instance = null,
    DirectTransferOptions? transferOptions = null) : BackgroundService, IDownloadClientImpl, IDirectDownloads
{
    public const string HttpClientName = "direct-download";
    private const string PartSuffix = ".krakarr-part";
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Ticks between looking for changes other modules made to the rows, such as an import.</summary>
    private const int RefreshTicks = 5;
    private const int MaxWastedRuns = 5;

    private readonly DirectTransferOptions _options = transferOptions ?? new();
    private readonly ConcurrentDictionary<string, Job> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly DirectRateLimiter _limiter = new(time);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DownloadClientSettings _settings = new();
    private volatile bool _settingsDirty = true;
    private volatile bool _changed = true;

    /// <summary>One download. Its fields change under the engine's lock, or by its own run.</summary>
    private sealed class Job(Download row, DirectDownloadState state)
    {
        private bool _unsaved;

        public Download Row { get; } = row;
        public DirectDownloadState State { get; } = state;
        public DirectTransfer? Transfer { get; set; }
        public Task? Running { get; set; }
        public CancellationTokenSource? Stop { get; set; }
        /// <summary>Runs in a row that failed without receiving anything.</summary>
        public int Failures { get; set; }
        public DateTimeOffset RetryAt { get; set; }
        /// <summary>The row couldn't be stored: try again on the next tick.</summary>
        public bool Unsaved { get => Volatile.Read(ref _unsaved); set => Volatile.Write(ref _unsaved, value); }
        public long LastReceived { get; set; }
        public double Rate { get; set; }

        /// <summary>The files of an imported download couldn't be deleted; don't try (and log) that every few seconds.</summary>
        public bool KeepImported { get; set; }

        public bool IsRunning => Running is { IsCompleted: false };
        public bool IsActive => IsRunning || (Failures > 0 && !Row.Paused);
        public string PartPath => Path.Combine(Row.SavePath, $"{Row.InfoHash[..16]}{PartSuffix}");
        public string FilePath => Path.Combine(Row.SavePath, State.FileName);
        public T Read<T>(Func<DirectDownloadState, T> read) => Transfer is { } t ? t.Read(read) : read(State);
    }

    public DownloadClientKind Kind => DownloadClientKind.Direct;
    public string Name => DownloadClients.Direct;
    public bool IsActive => !_jobs.IsEmpty || LastError is not null;
    public string? LastError { get; private set; }

    public Task<DownloadClientTestResult> TestAsync(DownloadClientSettings settings, CancellationToken ct = default) =>
        Task.FromResult(new DownloadClientTestResult(true, "Direct downloads (built-in)", null));

    public Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default) =>
        throw new InvalidOperationException("Direct downloads can't fetch torrents");

    public Task<Download> AddTorrentAsync(byte[] torrentData, AddTorrentOptions options, CancellationToken ct = default) =>
        throw new InvalidOperationException("Direct downloads can't fetch torrents");

    // ---- Background loop ----

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        settingsCache.Changed += key =>
        {
            if (key == DownloadClientSettings.SectionKey) _settingsDirty = true;
        };

        try
        {
            if (instance is not null) await instance.WhenActiveAsync(stoppingToken);
            while (!await TryLoadAsync(stoppingToken)) await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            _ready.TrySetResult();

            using var timer = new PeriodicTimer(_options.TickInterval);
            var tick = 0;
            do
            {
                try
                {
                    await TickAsync(++tick, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Direct download tick failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        finally
        {
            await Task.WhenAll(_jobs.Values.Select(StopAsync));
        }
    }

    private async Task<bool> TryLoadAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var rows = await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Downloads.AsNoTracking()
                .Where(d => d.Client == DownloadClients.Direct).ToListAsync(ct);
            foreach (var row in rows) _jobs[row.InfoHash] = new Job(row, DirectDownloadState.Parse(row.DirectState, row.Name));
            LastError = null;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not load the direct downloads");
            LastError = ex.Message;
            return false;
        }
    }

    private async Task TickAsync(int tick, CancellationToken ct)
    {
        if (_jobs.IsEmpty && !_changed) return;
        await _lock.WaitAsync(ct);
        try
        {
            if (_settingsDirty)
            {
                _settingsDirty = false;
                try
                {
                    await LoadSettingsAsync(ct);
                }
                catch
                {
                    _settingsDirty = true;
                    throw;
                }
            }

            if (tick % RefreshTicks == 0) await RefreshAsync(ct);
            foreach (var job in _jobs.Values)
            {
                if (job.Unsaved) await SaveAsync(job);
                MeasureRate(job);
            }

            StartQueued();
        }
        finally
        {
            _lock.Release();
        }

        // Nothing moves while every download is finished or paused: leave the clients alone.
        if (!_changed && !_jobs.Values.Any(j => j.IsActive)) return;
        _changed = false;
        await statusFeed.PublishAsync(Kind, GetStatuses(), ct);
    }

    private async Task LoadSettingsAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        _settings = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<DownloadClientSettings>(ct);
        _limiter.BytesPerSecond = (_settings.Direct?.MaxDownloadRateKiB ?? 0) * 1024L;
    }

    /// <summary>
    /// Picks up what other modules changed in the rows (imported, import failed, unlinked, deleted), and removes downloads
    /// that were imported: there is nothing to seed, so unlike a torrent they need not wait for a ratio.
    /// </summary>
    private async Task RefreshAsync(CancellationToken ct)
    {
        if (_jobs.IsEmpty) return;
        using var scope = scopeFactory.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Downloads.AsNoTracking()
            .Where(d => d.Client == DownloadClients.Direct)
            .Select(d => new { d.InfoHash, d.MovieId, d.SeriesId, d.MediaType, d.Imported, d.ImportedAt, d.ImportMessage })
            .ToDictionaryAsync(d => d.InfoHash, StringComparer.OrdinalIgnoreCase, ct);
        foreach (var (hash, job) in _jobs)
        {
            if (!rows.TryGetValue(hash, out var row))
            {
                await RemoveAsync(job, deleteData: false);
                continue;
            }

            var cached = job.Row;
            if (cached.Imported != row.Imported || cached.ImportMessage != row.ImportMessage || cached.MovieId != row.MovieId || cached.SeriesId != row.SeriesId) _changed = true;
            (cached.MovieId, cached.SeriesId, cached.MediaType) = (row.MovieId, row.SeriesId, row.MediaType);
            (cached.Imported, cached.ImportedAt, cached.ImportMessage) = (row.Imported, row.ImportedAt, row.ImportMessage);
            if (cached.CompletedAt is not null && SeedingPolicy.DeleteDataOnRemove(cached) && _settings.SeedLimitAction == SeedLimitAction.Remove && !job.KeepImported)
            {
                logger.LogInformation("{Name} was imported, removing the download and its data", LogValue.Clean(cached.Name));
                try
                {
                    await RemoveAsync(job, deleteData: true);
                }
                catch (InvalidOperationException ex)
                {
                    job.KeepImported = true;
                    logger.LogWarning(ex, "Could not remove an imported direct download");
                }
            }
        }
    }

    private void MeasureRate(Job job)
    {
        if (job.Transfer is not { } transfer)
        {
            job.Rate = 0;
            return;
        }

        var received = transfer.Received;
        var current = Math.Max(0, received - job.LastReceived) / _options.TickInterval.TotalSeconds;
        job.LastReceived = received;
        job.Rate = job.Rate == 0 ? current : job.Rate * 0.7 + current * 0.3;
    }

    private void StartQueued()
    {
        var free = Math.Clamp(_settings.Direct?.MaxActive ?? 3, 1, DirectDownloadSettings.MaxActiveLimit) - _jobs.Values.Count(j => j.IsRunning);
        if (free <= 0) return;
        var now = time.GetUtcNow();
        foreach (var job in _jobs.Values
                     .Where(j => !j.IsRunning && !j.Row.Paused && j.Row.CompletedAt is null && j.Row.State != DownloadState.Error && j.RetryAt <= now)
                     .OrderBy(j => j.Row.Added).Take(free).ToList())
        {
            job.Stop = new CancellationTokenSource();
            job.LastReceived = 0;
            job.Row.ErrorMessage = null;
            job.Transfer = new DirectTransfer(
                new DirectSource(httpClients.CreateClient(HttpClientName), job.Row.SourceUrl ?? string.Empty, _options),
                job.State, job.Row.SavePath, job.PartPath, _options, _limiter,
                (json, ct) => StoreProgressAsync(job, json, ct),
                path => storage.GetSpace(path)?.FreeBytes, logger);
            var (transfer, stop) = (job.Transfer, job.Stop.Token);
            job.Running = Task.Run(() => RunAsync(job, transfer, stop), CancellationToken.None);
        }
    }

    /// <summary>Runs a download to its end (finished, failed, to be tried later, or stopped). Never throws.</summary>
    private async Task RunAsync(Job job, DirectTransfer transfer, CancellationToken ct)
    {
        var row = job.Row;
        try
        {
            var path = await transfer.RunAsync(ct);
            (job.State.FileName, job.State.KeepFileName, job.State.FinishingAs) = (Path.GetFileName(path), true, null);
            (job.Failures, row.ErrorMessage, row.State, row.CompletedAt) = (0, null, DownloadState.Completed, time.GetUtcNow());
            logger.LogInformation("Download completed: {Name}", LogValue.Clean(row.Name));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Paused, removed or shutting down: the progress is stored.
        }
        catch (DirectDownloadException ex) when (ex.Kind == DirectFailure.Transient && !WastesEveryTry(job, transfer))
        {
            // Keep trying, less and less often. The stall check gives up on library downloads after the time set there.
            job.Failures = transfer.Received > 0 && job.Read(s => s.Ranges) ? 1 : job.Failures + 1;
            var wait = _options.RunDelays[Math.Min(job.Failures, _options.RunDelays.Count) - 1];
            if (ex.RetryAfter is { } asked && asked > wait) wait = asked < TimeSpan.FromHours(6) ? asked : TimeSpan.FromHours(6);
            job.RetryAt = time.GetUtcNow() + wait;
            row.ErrorMessage = ex.Message;
            logger.LogWarning("{Name}: {Problem}; trying again in {Wait}", LogValue.Clean(row.Name), LogValue.Clean(ex.Message), wait);
        }
        catch (Exception ex)
        {
            (row.ErrorMessage, job.Failures, row.State) = (PublicError.Describe(ex), 0, DownloadState.Error); // the reason first: statuses are read meanwhile
            logger.LogWarning(ex, "Direct download {Name} failed", LogValue.Clean(row.Name));
        }

        await SaveAsync(job);
        job.Transfer = null;
        _changed = true;
    }

    /// <summary>
    /// The server can't resume and dropped the file part-way again and again: every further try would fetch the same
    /// gigabytes for nothing.
    /// </summary>
    private static bool WastesEveryTry(Job job, DirectTransfer transfer) =>
        transfer.Received > 0 && job.Failures >= MaxWastedRuns && !job.Read(s => s.Ranges);

    private static async Task StopAsync(Job job)
    {
        var running = job.Running;
        if (job.Stop is { } stop) await stop.CancelAsync();
        if (running is not null) await running;
    }

    // ---- Stored state ----

    private async Task StoreProgressAsync(Job job, string json, CancellationToken ct)
    {
        job.Row.DirectState = json;
        await StoreAsync(job, ct);
    }

    /// <summary>Stores the row as it is now; when that fails (database busy), the next tick tries again.</summary>
    private async Task SaveAsync(Job job)
    {
        try
        {
            job.Row.DirectState = job.Read(s => s.Serialize());
            await StoreAsync(job, CancellationToken.None);
            job.Unsaved = false;
        }
        catch (Exception ex)
        {
            job.Unsaved = true;
            logger.LogWarning(ex, "Could not store the state of {Name}", LogValue.Clean(job.Row.Name));
        }
    }

    /// <summary>Writes only this engine's own columns: the importers change the others of the same row at any time.</summary>
    private async Task StoreAsync(Job job, CancellationToken ct)
    {
        var row = job.Row;
        if (row.CompletedAt is null) row.Name = job.Read(s => s.FileName);
        (row.Size, row.DownloadedBytes) = job.Read(s => (s.Length ?? 0, s.Downloaded));
        var status = StateOf(job);
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Downloads.Where(d => d.Id == row.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Name, row.Name)
                .SetProperty(d => d.State, status)
                .SetProperty(d => d.Paused, row.Paused)
                .SetProperty(d => d.Size, row.Size)
                .SetProperty(d => d.DownloadedBytes, row.DownloadedBytes)
                .SetProperty(d => d.CompletedAt, row.CompletedAt)
                .SetProperty(d => d.ErrorMessage, row.ErrorMessage)
                .SetProperty(d => d.DirectState, row.DirectState), ct);
    }

    // ---- Adding and controlling ----

    /// <summary>On standby the downloads still run in the other instance: waits until this one has taken them over.</summary>
    private async Task WhenReadyAsync(CancellationToken ct = default)
    {
        try
        {
            await _ready.Task.WaitAsync(ReadyTimeout, ct);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException("Direct downloads are not running yet. Try again in a moment.", ex);
        }
    }

    public async Task<Download> AddAsync(DirectDownloadRequest request, AddTorrentOptions options, CancellationToken ct = default)
    {
        var url = DirectSource.ParseUrl(request.Url).AbsoluteUri;
        if (request.Connections is < 1 or > DirectDownloadRequest.MaxConnections)
            throw new ArgumentException($"Use between 1 and {DirectDownloadRequest.MaxConnections} connections");
        var state = new DirectDownloadState { Connections = request.Connections, Checksum = DirectChecksum.Normalize(request.Checksum) };
        if (!string.IsNullOrWhiteSpace(request.FileName)) (state.FileName, state.KeepFileName) = (DirectFileName.Clean(request.FileName), true);

        await WhenReadyAsync(ct);
        using (var scope = scopeFactory.CreateScope())
        {
            var settings = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<DownloadClientSettings>(ct);
            options = options with { SavePath = SavePathGuard.Resolve(options, DownloadFolder.Resolve(settings with { Client = DownloadClientKind.Embedded }, paths)!, paths) };
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        ThrowIfKnown(hash);
        await ProbeAsync(url, state, ct);

        var row = new Download
        {
            Client = DownloadClients.Direct,
            InfoHash = hash,
            SourceUrl = url,
            DirectState = state.Serialize(),
            Name = state.FileName,
            Size = state.Length ?? 0,
            Category = string.IsNullOrWhiteSpace(options.Category) ? "default" : options.Category,
            SavePath = options.SavePath,
            Paused = options.Paused,
            MediaType = options.MediaType,
            MovieId = options.MovieId,
            SeriesId = options.SeriesId,
            EpisodeIds = options.EpisodeIds.ToList(),
            QualityId = options.QualityId,
            Revision = options.Revision,
            IndexerName = options.IndexerName,
        };

        await _lock.WaitAsync(ct);
        try
        {
            ThrowIfKnown(hash);
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            db.Downloads.Add(row);
            await db.SaveChangesAsync(ct);
            _jobs[hash] = new Job(row, state);
            _changed = true;
        }
        finally
        {
            _lock.Release();
        }

        logger.LogInformation("Added direct download {Name} ({Url}, {Connections} connection(s))", LogValue.Clean(row.Name), LogValue.Clean(DirectSource.Redact(url)), state.Connections);
        return row;
    }

    /// <summary>
    /// Asks the server about the file while the user is still there to fix a bad link. A server that is merely busy is no
    /// reason to refuse the download: it starts once the server answers.
    /// </summary>
    private async Task ProbeAsync(string url, DirectDownloadState state, CancellationToken ct)
    {
        var source = new DirectSource(httpClients.CreateClient(HttpClientName), url, _options with { ResponseTimeout = TimeSpan.FromSeconds(Math.Min(20, _options.ResponseTimeout.TotalSeconds)) });
        try
        {
            DirectTransfer.Apply(state, await source.ProbeAsync(ct));
        }
        catch (DirectDownloadException ex) when (ex.ServerBusy)
        {
            if (!state.KeepFileName) state.FileName = DirectFileName.Clean(DirectFileName.FromUrl(new Uri(url)));
        }
        catch (DirectDownloadException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    private void ThrowIfKnown(string hash)
    {
        if (_jobs.TryGetValue(hash, out var existing)) throw new InvalidOperationException($"This link was already added: {existing.Row.Name}");
    }

    public Task PauseAsync(string infoHash) => ChangeAsync(infoHash, async job =>
    {
        if (job.Row.CompletedAt is not null) return;
        job.Row.Paused = true;
        await StopAsync(job);
    });

    public Task ResumeAsync(string infoHash) => ChangeAsync(infoHash, async job =>
    {
        // A run that just failed may still be storing that: resuming before it's over would be overlooked.
        var over = job.Row.State == DownloadState.Error || job.RetryAt > time.GetUtcNow();
        if (over && job.Running is { } running) await running;
        job.Row.Paused = false;
        if (job.Row.CompletedAt is null && !job.IsRunning)
        {
            (job.Failures, job.RetryAt, job.Row.State, job.Row.ErrorMessage) = (0, default, DownloadState.Queued, null);
        }
    });

    private async Task ChangeAsync(string infoHash, Func<Job, Task> change)
    {
        await WhenReadyAsync();
        await _lock.WaitAsync();
        try
        {
            if (!_jobs.TryGetValue(infoHash, out var job)) throw new KeyNotFoundException(infoHash);
            await change(job);
            await SaveAsync(job);
            _changed = true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task RemoveAsync(string infoHash, bool deleteData)
    {
        await WhenReadyAsync();
        await _lock.WaitAsync();
        try
        {
            if (!_jobs.TryGetValue(infoHash, out var job)) throw new KeyNotFoundException(infoHash);
            await RemoveAsync(job, deleteData);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Forgets a download. Its partial file always goes: nothing could resume it afterwards. Call under the lock.</summary>
    private async Task RemoveAsync(Job job, bool deleteData)
    {
        await StopAsync(job);
        try
        {
            File.Delete(job.PartPath);
            if (deleteData && job.Row.CompletedAt is not null) File.Delete(job.FilePath);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing left to delete.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Could not delete the files of {job.Row.Name}: {PublicError.Describe(ex)}", ex);
        }

        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Downloads.Where(d => d.Id == job.Row.Id).ExecuteDeleteAsync();
        _jobs.TryRemove(job.Row.InfoHash, out _);
        _changed = true;
    }

    public void MarkImported(string infoHash)
    {
        if (!_jobs.TryGetValue(infoHash, out var job)) return;
        (job.Row.Imported, job.Row.ImportedAt) = (true, time.GetUtcNow());
        _changed = true;
    }

    // ---- Status ----

    public Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string infoHash, CancellationToken ct = default)
    {
        IReadOnlyList<(string, long)> files = _jobs.TryGetValue(infoHash, out var job) && job.Row.CompletedAt is not null
            ? [(job.FilePath, job.Row.Size)]
            : [];
        return Task.FromResult(files);
    }

    public IReadOnlyList<TorrentStatus> GetStatuses() => _jobs.Values.OrderByDescending(j => j.Row.Added).Select(BuildStatus).ToList();

    private static DownloadState StateOf(Job job)
    {
        if (job.Row.CompletedAt is not null) return DownloadState.Completed;
        if (job.Row.Paused) return DownloadState.Paused;
        if (job.Row.State == DownloadState.Error) return DownloadState.Error;
        // Waiting to try again counts as downloading, so the stall check sees a server that never comes back.
        return job.IsActive ? DownloadState.Downloading : DownloadState.Queued;
    }

    private static TorrentStatus BuildStatus(Job job)
    {
        var row = job.Row;
        var transfer = job.Transfer;
        var (length, downloaded, allowed, name) = job.Read(s => (s.Length, s.Downloaded, s.Connections, s.FileName));
        var rate = (long)job.Rate;
        var state = StateOf(job);
        return new TorrentStatus
        {
            Id = row.Id,
            InfoHash = row.InfoHash,
            Name = row.CompletedAt is null ? name : row.Name,
            State = state,
            Progress = ProgressOf(state, downloaded, length),
            Size = length ?? 0,
            Downloaded = downloaded,
            DownloadRate = state == DownloadState.Downloading ? rate : 0,
            EtaSeconds = state == DownloadState.Downloading && rate > 0 && length is { } size ? (size - downloaded) / rate : null,
            Category = row.Category,
            SavePath = row.SavePath,
            Added = row.Added,
            CompletedAt = row.CompletedAt,
            MovieId = row.MovieId,
            SeriesId = row.SeriesId,
            Imported = row.Imported,
            ImportMessage = row.ImportMessage,
            ErrorMessage = row.ErrorMessage ?? transfer?.Problem,
            Client = DownloadClients.Direct,
            Connections = transfer?.Connections ?? 0,
            ConnectionsLimit = allowed,
        };
    }

    /// <summary>Percent with two decimals, rounded down so that 100 means finished.</summary>
    private static double ProgressOf(DownloadState state, long downloaded, long? length)
    {
        if (state == DownloadState.Completed) return 100;
        return length is > 0 and var total ? Math.Floor(10_000.0 * downloaded / total) / 100 : 0;
    }

    public Task<TorrentDetails?> GetDetailsAsync(string infoHash, CancellationToken ct = default)
    {
        if (!_jobs.TryGetValue(infoHash, out var job)) return Task.FromResult<TorrentDetails?>(null);
        var status = BuildStatus(job);
        var transfer = job.Transfer;
        return Task.FromResult<TorrentDetails?>(new TorrentDetails
        {
            Status = status,
            Client = "Direct download",
            ClientState = transfer?.Phase ?? (job.Failures > 0 && !job.Row.Paused ? "Waiting to retry" : status.State.ToString()),
            SourceUrl = DirectSource.Redact(job.Row.SourceUrl ?? string.Empty),
            TotalSize = status.Size > 0 ? status.Size : null,
            SessionDownloaded = transfer?.Received,
            Connections = status.Connections,
            ConnectionsLimit = status.ConnectionsLimit,
            DownloadLimit = _limiter.BytesPerSecond,
            ContentPath = job.Row.CompletedAt is null ? job.PartPath : job.FilePath,
            Tags = [job.Row.Category],
            Files = [new TorrentFileDetails(0, status.Name, status.Size, status.Progress, "Normal", null)],
            Pieces = job.Read(s => s.Map()),
        });
    }
}
