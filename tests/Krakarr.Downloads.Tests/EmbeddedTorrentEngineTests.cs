using System.Net;
using System.Net.Sockets;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MonoTorrent.BEncoding;

namespace Krakarr.Downloads.Tests;

public sealed class EmbeddedTorrentEngineTests : IAsyncLifetime
{
    private const string Hash1 = "0123456789abcdef0123456789abcdef01234567";
    private const string Hash2 = "fedcba9876543210fedcba9876543210fedcba98";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "krakarr-embedded-tests-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider _services = null!;
    private KrakarrPaths _paths = null!;
    private SettingsCache _settingsCache = null!;
    private DownloadStatusFeed _statusFeed = null!;
    private EmbeddedTorrentEngine _engine = null!;

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        _services = services.BuildServiceProvider();

        _paths = new KrakarrPaths
        {
            ConfigDirectory = Path.Combine(_tempRoot, "config"),
            DefaultDownloadDirectory = Path.Combine(_tempRoot, "downloads"),
        };
        _paths.EnsureCreated();

        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync();
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(DefaultSettings());
        }

        _settingsCache = _services.GetRequiredService<SettingsCache>();
        _statusFeed = new DownloadStatusFeed(new NullEventHub());
        _engine = CreateEngine();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _engine.StopAsync(CancellationToken.None);
        }
        catch
        {
            // Ignore shutdown errors if already stopped.
        }

        _engine.Dispose();
        await _services.DisposeAsync();
        await _connection.DisposeAsync();

        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private EmbeddedTorrentEngine CreateEngine() => new(
        _services.GetRequiredService<IServiceScopeFactory>(),
        _paths,
        _settingsCache,
        _statusFeed,
        NullLogger<EmbeddedTorrentEngine>.Instance);

    private static DownloadClientSettings DefaultSettings(DownloadClientKind client = DownloadClientKind.Embedded) => new()
    {
        Client = client,
        ListenPort = GetAvailablePort(),
        EnableDht = false,
        EnablePortForwarding = false,
    };

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task StartAndWaitReadyAsync(CancellationToken ct)
    {
        await _engine.StartAsync(ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_engine.IsActive && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, ct);
        }

        Assert.True(_engine.IsActive, "EmbeddedTorrentEngine did not become active in time.");
    }

    private async Task<T> WithDb<T>(Func<KrakarrDbContext, Task<T>> f)
    {
        using var scope = _services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>());
    }

    private static byte[] CreateTorrentBytes(
        string name = "Sample.Movie.2025",
        long fileLength = 16384,
        bool isPrivate = false,
        string? comment = null,
        string? createdBy = null,
        string? announce = null,
        params (string Path, long Length)[] multiFiles)
    {
        var info = new BEncodedDictionary
        {
            ["name"] = new BEncodedString(name),
            ["piece length"] = new BEncodedNumber(16384),
            ["pieces"] = new BEncodedString(new byte[20]),
        };

        long totalSize;
        if (multiFiles.Length > 0)
        {
            var files = new BEncodedList();
            totalSize = 0;
            foreach (var (path, length) in multiFiles)
            {
                totalSize += length;
                var pathParts = new BEncodedList();
                foreach (var part in path.Split('/', '\\'))
                {
                    pathParts.Add(new BEncodedString(part));
                }

                files.Add(new BEncodedDictionary
                {
                    ["length"] = new BEncodedNumber(length),
                    ["path"] = pathParts,
                });
            }

            info["files"] = files;
        }
        else
        {
            totalSize = fileLength;
            info["length"] = new BEncodedNumber(fileLength);
        }

        var pieceCount = Math.Max(1, (int)Math.Ceiling(totalSize / 16384.0));
        info["pieces"] = new BEncodedString(new byte[pieceCount * 20]);

        if (isPrivate)
        {
            info["private"] = new BEncodedNumber(1);
        }

        var root = new BEncodedDictionary { ["info"] = info };
        if (announce is not null) root["announce"] = new BEncodedString(announce);
        if (comment is not null) root["comment"] = new BEncodedString(comment);
        if (createdBy is not null) root["created by"] = new BEncodedString(createdBy);
        root["creation date"] = new BEncodedNumber(1700000000);

        return root.Encode();
    }

    [Fact]
    public async Task Properties_and_test_return_expected_defaults()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(DownloadClientKind.Embedded, _engine.Kind);
        Assert.Equal(DownloadClients.Embedded, _engine.Name);
        Assert.False(_engine.IsActive);
        Assert.Null(_engine.LastError);

        var result = await _engine.TestAsync(new DownloadClientSettings(), ct);
        Assert.True(result.Success);
        Assert.Equal("MonoTorrent (built-in)", result.Version);
        Assert.Null(result.Message);
    }

    [Fact]
    public async Task Does_not_start_when_another_client_is_selected_and_no_embedded_downloads_exist()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithDb(async db =>
        {
            using var scope = _services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ISettingsService>()
                .SaveAsync(DefaultSettings(DownloadClientKind.QBittorrent), ct);
            return 0;
        });

        await _engine.StartAsync(ct);
        await Task.Delay(150, ct);

        Assert.False(_engine.IsActive);
        Assert.Null(_engine.LastError);
    }

    [Fact]
    public async Task Starts_and_restores_existing_downloads_even_when_another_client_is_selected()
    {
        var ct = TestContext.Current.CancellationToken;
        var torrentBytes = CreateTorrentBytes("Restored.Torrent");
        var torrentPath = Path.Combine(_paths.TorrentFilesDirectory, Hash1 + ".torrent");
        await File.WriteAllBytesAsync(torrentPath, torrentBytes, ct);
        var savePath = Path.Combine(_paths.DefaultDownloadDirectory, "movies");
        Directory.CreateDirectory(savePath);

        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>()
                .SaveAsync(DefaultSettings(DownloadClientKind.QBittorrent), ct);
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            db.Downloads.AddRange(
                new Download
                {
                    Client = DownloadClients.Embedded,
                    InfoHash = Hash1,
                    Name = "Restored.Torrent",
                    SavePath = savePath,
                    TorrentFilePath = torrentPath,
                    Paused = true,
                    Added = DateTimeOffset.UtcNow.AddMinutes(-10),
                },
                new Download
                {
                    Client = DownloadClients.Embedded,
                    InfoHash = Hash2,
                    Name = "Restored.Magnet",
                    SavePath = savePath,
                    MagnetUri = $"magnet:?xt=urn:btih:{Hash2}&dn=Restored.Magnet",
                    Paused = false,
                    Added = DateTimeOffset.UtcNow.AddMinutes(-5),
                },
                new Download
                {
                    Client = DownloadClients.Embedded,
                    InfoHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    Name = "Broken.Row",
                    SavePath = savePath,
                });
            await db.SaveChangesAsync(ct);
        }

        await StartAndWaitReadyAsync(ct);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_engine.GetStatuses().Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, ct);
        }

        var statuses = _engine.GetStatuses();
        Assert.Equal(2, statuses.Count);
        Assert.Equal(Hash2, statuses[0].InfoHash); // Ordered by Added descending
        Assert.Equal(Hash1, statuses[1].InfoHash);
        Assert.Equal(DownloadState.Paused, statuses[1].State);
    }

    [Fact]
    public async Task StopAsync_shuts_down_engine_and_clears_state()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);
        await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=StopTest", new AddTorrentOptions(), ct);
        Assert.Single(_engine.GetStatuses());

        await _engine.StopAsync(ct);

        Assert.False(_engine.IsActive);
        Assert.Empty(_engine.GetStatuses());
    }

    [Fact]
    public async Task AddMagnetAsync_validates_uri_and_persists_options()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _engine.AddMagnetAsync("not-a-magnet", new AddTorrentOptions(), ct));

        var options = new AddTorrentOptions
        {
            Category = "movies",
            Paused = true,
            MediaType = MediaType.Movie,
            MovieId = 42,
            QualityId = 7,
            Revision = 2,
            IndexerName = "TestIndexer",
            DisplayName = "FallbackName",
        };
        var row = await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1.ToUpperInvariant()}&dn=Movie.Name&xl=12345", options, ct);

        Assert.Equal(DownloadClients.Embedded, row.Client);
        Assert.Equal(Hash1, row.InfoHash);
        Assert.Equal("Movie.Name", row.Name);
        Assert.Equal("movies", row.Category);
        Assert.Equal(Path.Combine(_paths.DefaultDownloadDirectory, "movies"), row.SavePath);
        Assert.True(Directory.Exists(row.SavePath));
        Assert.True(row.Paused);
        Assert.Equal(MediaType.Movie, row.MediaType);
        Assert.Equal(42, row.MovieId);
        Assert.Equal(7, row.QualityId);
        Assert.Equal(2, row.Revision);
        Assert.Equal("TestIndexer", row.IndexerName);
        Assert.Equal(12345, row.Size);

        var status = Assert.Single(_engine.GetStatuses());
        Assert.Equal(DownloadState.Paused, status.State);
        Assert.Equal("Movie.Name", status.Name);
        Assert.Equal(42, status.MovieId);
    }

    [Fact]
    public async Task AddMagnetAsync_falls_back_to_display_name_and_hash_when_name_missing()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        var withDisplay = await _engine.AddMagnetAsync(
            $"magnet:?xt=urn:btih:{Hash1}",
            new AddTorrentOptions { DisplayName = "Display.Title", Paused = true },
            ct);
        var withoutDisplay = await _engine.AddMagnetAsync(
            $"magnet:?xt=urn:btih:{Hash2}",
            new AddTorrentOptions { Paused = true },
            ct);

        Assert.Equal("Display.Title", withDisplay.Name);
        Assert.Equal(Hash2, withoutDisplay.Name);
    }

    [Fact]
    public async Task AddMagnetAsync_rejects_duplicate_and_stale_database_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=First", new AddTorrentOptions { Paused = true }, ct);
        var dupEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=First", new AddTorrentOptions(), ct));
        Assert.Contains("Torrent already exists", dupEx.Message);

        await WithDb(async db =>
        {
            db.Downloads.Add(new Download
            {
                Client = DownloadClients.QBittorrent,
                InfoHash = Hash2,
                Name = "OtherClient",
                SavePath = _paths.DefaultDownloadDirectory,
            });
            return await db.SaveChangesAsync(ct);
        });

        var staleEx = await Assert.ThrowsAsync<StaleDownloadException>(() =>
            _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash2}", new AddTorrentOptions(), ct));
        Assert.Equal(Hash2, staleEx.InfoHash);
    }

    [Fact]
    public async Task AddTorrentAsync_validates_bytes_writes_torrent_file_and_exposes_files()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _engine.AddTorrentAsync([1, 2, 3, 4], new AddTorrentOptions(), ct));

        var torrentBytes = CreateTorrentBytes(
            name: "Series.S01",
            multiFiles: [("Episode1.mkv", 10000), ("Episode2.mkv", 6384)]);

        var row = await _engine.AddTorrentAsync(torrentBytes, new AddTorrentOptions
        {
            Category = "tv",
            Paused = true,
            MediaType = MediaType.Series,
            SeriesId = 9,
            EpisodeIds = [101, 102],
        }, ct);

        Assert.NotNull(row.TorrentFilePath);
        Assert.True(File.Exists(row.TorrentFilePath));
        Assert.Equal(16384, row.Size);
        Assert.Equal("Series.S01", row.Name);
        Assert.Equal(9, row.SeriesId);
        Assert.Equal([101, 102], row.EpisodeIds);

        var files = await _engine.GetFilesAsync(row.InfoHash, ct);
        Assert.Equal(2, files.Count);
        Assert.Contains(files, f => f.Path.EndsWith("Episode1.mkv", StringComparison.Ordinal) && f.Length == 10000);
        Assert.Contains(files, f => f.Path.EndsWith("Episode2.mkv", StringComparison.Ordinal) && f.Length == 6384);
    }

    [Fact]
    public async Task Pause_and_resume_update_database_and_status()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => _engine.PauseAsync(Hash1));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _engine.ResumeAsync(Hash1));

        await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=PauseTest", new AddTorrentOptions(), ct);

        await _engine.PauseAsync(Hash1);
        var pausedRow = await WithDb(db => db.Downloads.SingleAsync(d => d.InfoHash == Hash1, ct));
        Assert.True(pausedRow.Paused);
        Assert.Equal(DownloadState.Paused, Assert.Single(_engine.GetStatuses()).State);

        await _engine.ResumeAsync(Hash1);
        var resumedRow = await WithDb(db => db.Downloads.SingleAsync(d => d.InfoHash == Hash1, ct));
        Assert.False(resumedRow.Paused);
        Assert.NotEqual(DownloadState.Paused, Assert.Single(_engine.GetStatuses()).State);
    }

    [Fact]
    public async Task RemoveAsync_deletes_db_row_status_and_torrent_file()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        var row = await _engine.AddTorrentAsync(CreateTorrentBytes("RemoveMe"), new AddTorrentOptions { Paused = true }, ct);
        var torrentFile = row.TorrentFilePath!;
        Assert.True(File.Exists(torrentFile));

        await _engine.RemoveAsync(row.InfoHash, deleteData: true);

        Assert.Empty(_engine.GetStatuses());
        Assert.False(File.Exists(torrentFile));
        Assert.Equal(0, await WithDb(db => db.Downloads.CountAsync(ct)));

        // Removing an unknown hash is a no-op.
        await _engine.RemoveAsync(Hash2, deleteData: false);
    }

    [Fact]
    public async Task GetFilesAsync_returns_empty_for_unknown_or_magnet_without_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        Assert.Empty(await _engine.GetFilesAsync(Hash1, ct));

        await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=NoMeta", new AddTorrentOptions { Paused = true }, ct);
        Assert.Empty(await _engine.GetFilesAsync(Hash1, ct));
    }

    [Fact]
    public async Task GetDetailsAsync_returns_null_when_missing_and_full_metadata_for_torrent()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        Assert.Null(await _engine.GetDetailsAsync(Hash1, ct));

        var torrentBytes = CreateTorrentBytes(
            name: "Detail.Movie",
            fileLength: 32768,
            isPrivate: true,
            comment: "Sample comment",
            createdBy: "KrakarrTest",
            announce: "http://tracker.example.com/announce");

        var row = await _engine.AddTorrentAsync(torrentBytes, new AddTorrentOptions { Category = "movies", Paused = true }, ct);
        var details = await _engine.GetDetailsAsync(row.InfoHash, ct);

        Assert.NotNull(details);
        Assert.Equal("Built-in (MonoTorrent)", details.Client);
        Assert.Equal(row.InfoHash, details.InfoHashV1);
        Assert.Equal("Sample comment", details.Comment);
        Assert.Equal("KrakarrTest", details.CreatedBy);
        Assert.NotNull(details.CreationDate);
        Assert.True(details.IsPrivate);
        Assert.Equal(16384, details.PieceSize);
        Assert.Equal(2, details.PieceCount);
        Assert.Equal(32768, details.TotalSize);
        Assert.Equal(32768, details.SelectedSize);
        Assert.Equal(["movies"], details.Tags);
        Assert.NotNull(details.MagnetUri);
        Assert.Contains("xt=urn:btih:" + row.InfoHash, details.MagnetUri);
        Assert.Contains("tr=" + Uri.EscapeDataString("http://tracker.example.com/announce"), details.MagnetUri);
        Assert.NotNull(details.Pieces);
        Assert.Single(details.Files);
        Assert.Contains(details.Trackers, t => t.Url == "** [DHT] **" && t.Status == "Disabled");
        Assert.Contains(details.Trackers, t => t.Url == "** [PeX] **" && t.Status == "Disabled");
        Assert.Contains(details.Trackers, t => t.Url == "http://tracker.example.com/announce");
    }

    [Fact]
    public async Task MarkImported_updates_cached_status()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);

        await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=ImportTest", new AddTorrentOptions { Paused = true }, ct);
        Assert.False(Assert.Single(_engine.GetStatuses()).Imported);

        _engine.MarkImported(Hash1);
        Assert.True(Assert.Single(_engine.GetStatuses()).Imported);

        // Unknown hash is safely ignored.
        _engine.MarkImported(Hash2);
    }

    [Fact]
    public async Task Uses_custom_download_directory_from_settings_when_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        var customDir = Path.Combine(_tempRoot, "custom-downloads");
        using (var scope = _services.CreateScope())
        {
            var s = DefaultSettings() with { DownloadDirectory = customDir };
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(s, ct);
        }

        await StartAndWaitReadyAsync(ct);
        var row = await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=CustomDir", new AddTorrentOptions { Category = "tv", Paused = true }, ct);

        Assert.Equal(Path.Combine(customDir, "tv"), row.SavePath);
        Assert.True(Directory.Exists(row.SavePath));
    }

    [Theory]
    [InlineData("../../config")]
    [InlineData("../config/keys")]
    [InlineData("..")]
    [InlineData("/krakarr-elsewhere")]
    [InlineData("nul\0l")]
    public async Task Category_cannot_lead_out_of_the_download_directory(string category)
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);
        var options = new AddTorrentOptions { Category = category, Paused = true };

        await Assert.ThrowsAsync<ArgumentException>(() => _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=Evil", options, ct));
        Assert.Empty(_engine.GetStatuses());
    }

    [Fact]
    public async Task Nested_category_and_linked_category_folder_work_but_not_a_link_into_the_config_directory()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartAndWaitReadyAsync(ct);
        var otherDisk = Directory.CreateDirectory(Path.Combine(_tempRoot, "disk2")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(_paths.DefaultDownloadDirectory, "movies"), otherDisk);
        Directory.CreateSymbolicLink(Path.Combine(_paths.DefaultDownloadDirectory, "evil"), _paths.ConfigDirectory);

        var nested = await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash1}&dn=A", new AddTorrentOptions { Category = "tv/anime", Paused = true }, ct);
        Assert.Equal(Path.Combine(_paths.DefaultDownloadDirectory, "tv", "anime"), nested.SavePath);
        await _engine.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash2}&dn=B", new AddTorrentOptions { Category = "movies", Paused = true }, ct);

        await Assert.ThrowsAsync<ArgumentException>(() => _engine.AddMagnetAsync(
            "magnet:?xt=urn:btih:1111111111111111111111111111111111111111&dn=C", new AddTorrentOptions { Category = "evil", Paused = true }, ct));
    }
}
