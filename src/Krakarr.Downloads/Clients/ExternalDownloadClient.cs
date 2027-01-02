using System.Collections.Concurrent;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Logging;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MonoTorrent;

namespace Krakarr.Downloads.Clients;

/// <summary>
/// An external download client as the rest of Krakarr uses it: keeps its rows in the Download table in step with what the client's
/// plugin (<see cref="IDownloadClient"/>) reports, translates paths and applies the seeding policy. While the plugin isn't loaded its
/// rows stay as they are and every request is refused. <see cref="ExternalDownloadClients"/> creates one per client and has it sync.
/// </summary>
public sealed class ExternalDownloadClient(
    string name,
    DownloadClientDirectory directory,
    IServiceScopeFactory scopeFactory,
    DownloadStatusFeed statusFeed,
    ILogger logger) : IDownloadClientImpl
{
    /// <summary>Freshly added torrents may not be listed yet; don't treat them as removed.</summary>
    private static readonly TimeSpan AddGracePeriod = TimeSpan.FromSeconds(30);

    private readonly record struct Connected(IDownloadClient Client, DownloadClientConnection Connection)
    {
        public PluginValues Settings => Connection.Settings;
    }

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private ConcurrentDictionary<string, TorrentStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastErrorLog = DateTimeOffset.MinValue;
    private string? _displayName;
    private string? _lastError;

    public string Name => name;

    /// <summary>The plugin's, also after it was unloaded.</summary>
    public string DisplayName
    {
        get
        {
            if (directory.Find(name) is { } client) _displayName = client.DisplayName;
            return _displayName ?? name;
        }
    }

    public bool IsActive { get; private set; }

    public string? Unavailable => directory.Find(name) is null ? "its plugin isn't loaded" : null;

    public string? LastError => Unavailable ?? _lastError;

    // ---- Sync ---------------------------------------------------------------------------------

    /// <summary>One round of the background sync. Never throws, except when it is cancelled.</summary>
    internal async Task PollAsync(DownloadClientSettings settings, CancellationToken ct)
    {
        IsActive = true;
        try
        {
            await SyncAsync(settings, ct);
            _lastError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _lastError = ex.Message;
            if (DateTimeOffset.UtcNow - _lastErrorLog > TimeSpan.FromMinutes(1))
            {
                _lastErrorLog = DateTimeOffset.UtcNow;
                logger.LogWarning("{Client} sync failed: {Message}", DisplayName, ex.Message);
            }

            await ClearAsync(ct);
        }
    }

    /// <summary>It is no longer needed: not the selected client, and it owns no downloads.</summary>
    internal async Task DeactivateAsync(CancellationToken ct)
    {
        IsActive = false;
        _lastError = null;
        await ClearAsync(ct);
    }

    private async Task ClearAsync(CancellationToken ct)
    {
        if (!_statuses.IsEmpty) _statuses = new(StringComparer.OrdinalIgnoreCase);
        await statusFeed.PublishAsync(name, [], ct);
    }

    /// <summary>Gets the client's downloads and reconciles them with the Download table.</summary>
    public async Task SyncAsync(DownloadClientSettings settings, CancellationToken ct)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            var connected = Connect(settings);
            var (client, connection) = connected;
            var downloads = await client.ListAsync(connection.Settings, ct);
            var index = new Dictionary<string, ClientDownload>(StringComparer.OrdinalIgnoreCase);
            foreach (var download in downloads)
            {
                foreach (var key in Keys(download)) index.TryAdd(key, download);
            }

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var rows = await db.Downloads.Where(d => d.Client == name).ToListAsync(ct);
            var now = DateTimeOffset.UtcNow;

            // Pair DB rows with the client's downloads (by any of their hashes).
            var matched = new List<(Download Row, ClientDownload Download)>();
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (index.TryGetValue(row.InfoHash, out var download) && claimed.Add(download.Id)) matched.Add((row, download));
            }

            // Those the user marked as Krakarr's directly in the client: track them as manual downloads.
            foreach (var download in downloads.Where(d => !claimed.Contains(d.Id)))
            {
                if (await TrackManualAsync(db, download, connection, now, ct) is not { } row) continue;
                claimed.Add(download.Id);
                matched.Add((row, download));
            }

            foreach (var (row, download) in matched) UpdateRow(row, download, connection, now);

            // Rows whose download disappeared from the client (or is no longer marked as Krakarr's).
            var matchedRows = matched.Select(m => m.Row).ToHashSet();
            foreach (var row in rows.Where(r => !matchedRows.Contains(r) && now - r.Added >= AddGracePeriod)) Forget(db, row);

            await ApplySeedingPolicyAsync(connected, settings, matched, db, now, ct);
            await db.SaveChangesAsync(ct);

            var statuses = new ConcurrentDictionary<string, TorrentStatus>(StringComparer.OrdinalIgnoreCase);
            foreach (var (row, download) in matched) statuses[row.InfoHash] = BuildStatus(row, download);
            _statuses = statuses;
            await statusFeed.PublishAsync(name, GetStatuses(), ct);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>The hash Krakarr uses to identify this download.</summary>
    private static string HashOf(ClientDownload download) => (string.IsNullOrEmpty(download.InfoHash) ? download.Id : download.InfoHash).ToLowerInvariant();

    /// <summary>Everything a row of this download may be stored under.</summary>
    private static IEnumerable<string> Keys(ClientDownload download) =>
        download.OtherHashes.Prepend(download.Id).Prepend(HashOf(download)).Where(k => !string.IsNullOrEmpty(k)).Select(k => k.ToLowerInvariant());

    /// <summary>Adds a row for a download the user marked in the client; null when another client owns it.</summary>
    private async Task<Download?> TrackManualAsync(KrakarrDbContext db, ClientDownload download, DownloadClientConnection connection, DateTimeOffset now, CancellationToken ct)
    {
        var keys = Keys(download).ToList();
        if (await db.Downloads.AnyAsync(d => keys.Contains(d.InfoHash), ct)) return null;

        var row = new Download
        {
            Client = name,
            InfoHash = HashOf(download),
            Name = download.Name,
            Category = string.IsNullOrEmpty(download.Category) ? "default" : download.Category,
            SavePath = RemotePaths.ToLocal(download.SavePath ?? string.Empty, connection),
            Added = download.Added ?? now,
        };
        db.Downloads.Add(row);
        return row;
    }

    private string RemovedMessage => $"Removed from {DisplayName}";

    /// <summary>Copies the download's current state from the client onto its row.</summary>
    private void UpdateRow(Download row, ClientDownload download, DownloadClientConnection connection, DateTimeOffset now)
    {
        row.Name = download.Name;
        row.Size = download.Size;
        row.UploadedBytes = download.Uploaded;
        row.DownloadedBytes = download.Downloaded;
        if (download.SavePath is { } savePath) row.SavePath = RemotePaths.ToLocal(savePath, connection);
        row.State = download.State;
        row.Paused = row.State == DownloadState.Paused;
        row.ErrorMessage = row.State == DownloadState.Error ? download.Error ?? $"{DisplayName} reports an error" : null;
        if (download.Completed && row.CompletedAt is null)
        {
            row.CompletedAt = download.CompletedAt ?? now;
            logger.LogInformation("{Client} download completed: {Name}", DisplayName, row.Name);
        }

        if (row.ImportMessage == RemovedMessage) row.ImportMessage = null; // it came back
    }

    /// <summary>A row whose download left the client: dropped when nothing waits on it, else marked so its title is free for a new search.</summary>
    private void Forget(KrakarrDbContext db, Download row)
    {
        if (row.Imported || (row.MovieId is null && row.SeriesId is null))
        {
            db.Downloads.Remove(row);
        }
        else if (row.ImportMessage is null)
        {
            row.ImportMessage = RemovedMessage; // frees the movie for a new search
        }
    }

    /// <summary>
    /// Removes or stops finished torrents once Krakarr's seeding limit is reached. With both limits at 0 nothing
    /// happens here and the client's own share limits apply.
    /// </summary>
    private async Task ApplySeedingPolicyAsync(Connected connected, DownloadClientSettings settings,
        List<(Download Row, ClientDownload Download)> matched, KrakarrDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var client = connected.Client;
        var seedRules = await IndexerSeedRules.LoadAsync(db, matched.Select(m => m.Row), ct);
        foreach (var (row, download) in matched.ToList())
        {
            if (download.Completed && row.State == DownloadState.Seeding && SeedingPolicy.ImportFailed(row))
            {
                logger.LogInformation("Import of {Name} failed, stopping it in {Client} instead of seeding", row.Name, DisplayName);
                await client.PauseAsync(connected.Settings, download.Id, ct);
                row.State = DownloadState.Paused;
                row.Paused = true;
                continue;
            }

            if (!download.Completed || !SeedingPolicy.IsDone(seedRules.For(row, settings), row, download.Ratio, now)) continue;

            if (settings.SeedLimitAction == SeedLimitAction.Remove)
            {
                var deleteData = SeedingPolicy.DeleteDataOnRemove(row);
                logger.LogInformation("Seeding limit reached for {Name}, removing it from {Client}{Data}", row.Name, DisplayName, deleteData ? " with its data" : string.Empty);
                await client.RemoveAsync(connected.Settings, download.Id, deleteData, ct);
                matched.Remove((row, download));
                db.Downloads.Remove(row);
            }
            else if (row.State == DownloadState.Seeding)
            {
                logger.LogInformation("Seeding limit reached for {Name}, stopping it in {Client}", row.Name, DisplayName);
                await client.PauseAsync(connected.Settings, download.Id, ct);
                row.State = DownloadState.Paused;
                row.Paused = true;
            }
        }
    }

    private TorrentStatus BuildStatus(Download row, ClientDownload d) => new()
    {
        Id = row.Id,
        InfoHash = row.InfoHash,
        Name = d.Name,
        State = row.State,
        Progress = Math.Round(d.Progress * 100, 2),
        Size = row.Size,
        Downloaded = d.Downloaded,
        Uploaded = d.Uploaded,
        DownloadRate = d.DownloadRate,
        UploadRate = d.UploadRate,
        Seeds = d.Seeds,
        Leechers = d.Leechers,
        Ratio = Math.Round(d.Ratio, 3),
        EtaSeconds = d.EtaSeconds,
        Category = string.IsNullOrEmpty(d.Category) ? row.Category : d.Category,
        SavePath = row.SavePath,
        Added = row.Added,
        CompletedAt = row.CompletedAt,
        MovieId = row.MovieId,
        SeriesId = row.SeriesId,
        Imported = row.Imported,
        ImportMessage = row.ImportMessage,
        ErrorMessage = row.ErrorMessage,
        Client = name,
    };

    // ---- ITorrentEngine ----------------------------------------------------------------------

    public async Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default)
    {
        if (!MagnetLink.TryParse(magnetUri, out var magnet) || magnet is null) throw new ArgumentException("Invalid magnet link", nameof(magnetUri));

        var hash = magnet.InfoHashes.V1OrV2.ToHex().ToLowerInvariant();
        return await AddAsync(new NewDownload { Name = magnet.Name ?? options.DisplayName ?? hash, InfoHash = hash, Magnet = magnetUri }, hash, magnet.Size ?? 0, options, ct);
    }

    public async Task<Download> AddTorrentAsync(byte[] torrentData, AddTorrentOptions options, CancellationToken ct = default)
    {
        Torrent torrent;
        try
        {
            torrent = Torrent.Load(torrentData);
        }
        catch (Exception ex)
        {
            throw new ArgumentException("Invalid torrent file", nameof(torrentData), ex);
        }

        var hash = torrent.InfoHashes.V1OrV2.ToHex().ToLowerInvariant();
        return await AddAsync(new NewDownload { Name = torrent.Name, InfoHash = hash, File = torrentData }, hash, torrent.Size, options, ct);
    }

    private async Task<Download> AddAsync(NewDownload download, string hash, long size, AddTorrentOptions options, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        try
        {
            var (client, connection) = await ConnectAsync(ct);
            if (_statuses.TryGetValue(hash, out var existing)) throw new InvalidOperationException($"Torrent already exists: {existing.Name}");

            // A row whose torrent isn't listed in the client (removed there, or not synced yet); the router decides.
            if (await db.Downloads.AnyAsync(d => d.InfoHash == hash, ct)) throw new StaleDownloadException(hash);

            // Its own limits also go to the client, whose global share limits could otherwise stop the torrent too early.
            var seeding = options.IndexerId is { } indexerId && client.Descriptor.Features.HasFlag(DownloadClientFeatures.SeedLimits)
                ? await db.Indexers.AsNoTracking().Where(i => i.Id == indexerId).Select(i => new { i.SeedRatio, i.SeedTimeMinutes }).FirstOrDefaultAsync(ct)
                : null;
            download = download with
            {
                Category = string.IsNullOrWhiteSpace(connection.Category) ? options.Category : connection.Category,
                SavePath = string.IsNullOrWhiteSpace(options.SavePath) ? connection.SavePath : RemotePaths.ToRemote(options.SavePath, connection),
                Paused = options.Paused,
                SeedRatio = seeding?.SeedRatio,
                SeedMinutes = seeding?.SeedTimeMinutes,
            };
            await client.AddAsync(connection.Settings, download, ct);

            var row = new Download
            {
                Client = name,
                InfoHash = hash,
                Name = download.Name,
                Category = string.IsNullOrWhiteSpace(download.Category) ? "default" : download.Category,
                MagnetUri = download.Magnet,
                SavePath = string.IsNullOrWhiteSpace(download.SavePath) ? string.Empty : RemotePaths.ToLocal(download.SavePath, connection),
                Size = size,
                Paused = options.Paused,
                MediaType = options.MediaType,
                MovieId = options.MovieId,
                SeriesId = options.SeriesId,
                EpisodeIds = options.EpisodeIds.ToList(),
                QualityId = options.QualityId,
                Revision = options.Revision,
                IndexerName = options.IndexerName,
                IndexerId = options.IndexerId,
            };
            db.Downloads.Add(row);
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Added torrent {Name} ({Hash}) to {Client}", LogValue.Clean(row.Name), hash, DisplayName);
            return row;
        }
        catch (DownloadClientException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    public async Task PauseAsync(string infoHash)
    {
        var (connected, download) = await RequireAsync(infoHash);
        await connected.Client.PauseAsync(connected.Settings, download.Id);
    }

    public async Task ResumeAsync(string infoHash)
    {
        var (connected, download) = await RequireAsync(infoHash);
        await connected.Client.ResumeAsync(connected.Settings, download.Id);
    }

    public async Task RemoveAsync(string infoHash, bool deleteData)
    {
        var connected = await ConnectAsync(CancellationToken.None);
        var download = await FindAsync(connected, infoHash, CancellationToken.None);
        if (download is not null) await connected.Client.RemoveAsync(connected.Settings, download.Id, deleteData);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var deleted = await db.Downloads.Where(d => d.InfoHash == infoHash && d.Client == name).ExecuteDeleteAsync();
        if (download is null && deleted == 0) throw new KeyNotFoundException(infoHash);

        _statuses.TryRemove(infoHash, out _);
    }

    public IReadOnlyList<TorrentStatus> GetStatuses() => _statuses.Values.OrderByDescending(s => s.Added).ToList();

    public async Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string infoHash, CancellationToken ct = default)
    {
        var connected = await ConnectAsync(ct);
        if (await FindAsync(connected, infoHash, ct) is not { } download) return [];

        var files = await connected.Client.FilesAsync(connected.Settings, download.Id, ct);
        var root = RemotePaths.ToLocal(download.SavePath ?? string.Empty, connected.Connection);
        return files.Select(f => (Path.Combine(root, f.Path.Replace('\\', '/')), f.Size)).ToList();
    }

    public async Task<TorrentDetails?> GetDetailsAsync(string infoHash, CancellationToken ct = default)
    {
        var connected = await ConnectAsync(ct);
        return await FindAsync(connected, infoHash, ct) is { } download && _statuses.TryGetValue(infoHash, out var status)
            ? await connected.Client.DetailsAsync(connected.Settings, download.Id, status, ct)
            : null;
    }

    /// <summary>Nothing to do: the sync reads the Imported flag from the database before applying the seeding policy.</summary>
    public void MarkImported(string infoHash)
    {
    }

    public async Task<DownloadClientTestResult> TestAsync(DownloadClientSettings settings, CancellationToken ct = default)
    {
        try
        {
            var (client, connection) = Connect(settings);
            return await client.TestAsync(connection.Settings, ct);
        }
        catch (DownloadClientException ex)
        {
            return new DownloadClientTestResult(false, null, ex.Message);
        }
    }

    // ---- Helpers ----------------------------------------------------------------------------

    private async Task<Connected> ConnectAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        return Connect(await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<DownloadClientSettings>(ct));
    }

    /// <exception cref="DownloadClientException">Its plugin isn't loaded, or it isn't set up.</exception>
    private Connected Connect(DownloadClientSettings settings)
    {
        if (directory.Find(name) is not { } client) throw new DownloadClientException($"{DisplayName} can't be used: {Unavailable}. Load it in Settings → Download client.");
        _displayName = client.DisplayName;
        var connection = settings.Clients.GetValueOrDefault(name) ?? new();
        return DownloadClientDirectory.Problem(client, connection.Settings) is { } problem ? throw new DownloadClientException(problem) : new(client, connection);
    }

    /// <summary>Finds a download by any of its hashes, among those the client reports as Krakarr's only.</summary>
    private static async Task<ClientDownload?> FindAsync(Connected connected, string infoHash, CancellationToken ct) =>
        (await connected.Client.ListAsync(connected.Settings, ct)).FirstOrDefault(d => Keys(d).Contains(infoHash, StringComparer.OrdinalIgnoreCase));

    private async Task<(Connected Connected, ClientDownload Download)> RequireAsync(string infoHash)
    {
        var connected = await ConnectAsync(CancellationToken.None);
        return (connected, await FindAsync(connected, infoHash, CancellationToken.None) ?? throw new KeyNotFoundException(infoHash));
    }
}
