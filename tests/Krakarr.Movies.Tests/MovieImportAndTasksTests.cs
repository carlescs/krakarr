using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.MediaServers;
using Krakarr.Core.Metadata;
using Krakarr.Core.Push;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Krakarr.Media;
using Krakarr.Media.Files;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Movies.Tests;

public sealed class MovieImportAndTasksTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-movies");
    private readonly FakeEngine _engine;

    public MovieImportAndTasksTests() => _engine = new FakeEngine(_root.FullName);
    private readonly RecordingNotifier _mediaServers = new();
    private readonly RecordingPush _push = new();
    private ServiceProvider _services = null!;

    private sealed class RecordingNotifier : IMediaServerNotifier
    {
        public List<string> Paths { get; } = [];
        public void PathChanged(string path) => Paths.Add(path);
    }

    private readonly RecordingHistory _history = new();

    /// <summary>Keeps the history entries that were announced.</summary>
    private sealed class RecordingHistory : IEventHub
    {
        public List<HistoryEntry> Entries { get; } = [];

        public Task PublishAsync(string eventName, object? payload, CancellationToken cancellationToken = default)
        {
            if (payload is HistoryEntry entry) Entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task PublishToUserAsync(int userId, string eventName, object? payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingPush : IPushNotifier
    {
        public List<PushMessage> Sent { get; } = [];
        public void Send(PushMessage message) => Sent.Add(message);
    }

    private sealed class FakeEngine(string savePath) : ITorrentEngine
    {
        public List<(string Path, long Length)> Files { get; } = [];
        public List<(string Uri, AddTorrentOptions Options)> Added { get; } = [];
        public Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default)
        {
            Added.Add((magnetUri, options));
            return Task.FromResult(new Download
            {
                InfoHash = Guid.NewGuid().ToString("N"),
                Name = "Movie",
                SavePath = savePath,
                MovieId = options.MovieId,
                IndexerName = options.IndexerName,
            });
        }
        public Task<Download> AddTorrentAsync(byte[] torrentData, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PauseAsync(string infoHash) => Task.CompletedTask;
        public Task ResumeAsync(string infoHash) => Task.CompletedTask;
        public Task RemoveAsync(string infoHash, bool deleteData) => Task.CompletedTask;
        public IReadOnlyList<TorrentStatus> GetStatuses() => [];
        public Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string infoHash, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string Path, long Length)>>(Files);
        public void MarkImported(string infoHash) { }
        public Task<TorrentDetails?> GetDetailsAsync(string infoHash, CancellationToken ct = default) => Task.FromResult<TorrentDetails?>(null);
    }

    private sealed class FakeIndexerSearch : IIndexerSearchService
    {
        public IndexerSearchResult NextResult { get; set; } = new([], [], []);
        public Task<IndexerSearchResult> SearchAsync(SearchCriteria criteria, IReadOnlyCollection<int>? indexerIds = null, CancellationToken ct = default) =>
            Task.FromResult(NextResult);
        public Task<IndexerSearchRun> StartAsync(SearchCriteria criteria, IReadOnlyCollection<int>? indexerIds = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDownloadService(FakeEngine engine) : IDownloadService
    {
        public Task<Download> GrabAsync(ReleaseInfo release, AddTorrentOptions options, CancellationToken ct = default) =>
            engine.AddMagnetAsync(release.DownloadUrl ?? release.MagnetUrl ?? "", options, ct);
    }

    private readonly FakeIndexerSearch _indexerSearch = new();

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddSingleton<IEventHub>(_history);
        services.AddSingleton<ITorrentEngine>(_engine);
        services.AddSingleton<IMediaServerNotifier>(_mediaServers);
        services.AddSingleton<IPushNotifier>(_push);
        services.AddSingleton<IIndexerSearchService>(_indexerSearch);
        services.AddSingleton<IDownloadService>(new FakeDownloadService(_engine));
        services.AddSingleton<IFileTransfer, FileTransfer>();
        services.AddSingleton<ArchiveExtractor>();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddKrakarrMovies();
        _services = services.BuildServiceProvider();
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    [Fact]
    public async Task ImportAsync_imports_video_file_updates_movie_and_upgrades()
    {
        var ct = TestContext.Current.CancellationToken;
        var movieDir = Path.Combine(_root.FullName, "The Matrix (1999)");
        var dlDir = Path.Combine(_root.FullName, "downloads", "matrix");
        Directory.CreateDirectory(movieDir);
        Directory.CreateDirectory(dlDir);

        var source1 = Path.Combine(dlDir, "The.Matrix.1999.720p.WEB-DL.mkv");
        await File.WriteAllBytesAsync(source1, new byte[2048], ct);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        await settings.SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0, RenameFiles = true, UseHardlinks = false, RecycleBinPath = Path.Combine(_root.FullName, "bin") }, ct);

        var profile = new QualityProfile
        {
            Name = "HD",
            AllowedQualityIds = [Qualities.WebDl720.Id, Qualities.Bluray1080.Id],
        };
        var movie = new Movie { TmdbId = 603, Title = "The Matrix", Year = 1999, Path = movieDir, QualityProfile = profile, Monitored = true };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);

        var dl1 = new Download
        {
            InfoHash = "1111111111111111111111111111111111111111",
            Name = "The.Matrix.1999.720p.WEB-DL-GRP",
            SavePath = dlDir,
            MovieId = movie.Id,
            IndexerName = "TestIdx",
        };
        db.Downloads.Add(dl1);
        await db.SaveChangesAsync(ct);

        _engine.Files.Clear();
        _engine.Files.Add((source1, 2048));

        var importer = scope.ServiceProvider.GetRequiredService<MovieImportService>();
        await importer.ImportAsync(dl1, ct);

        var reloaded = await db.Movies.Include(m => m.MovieFile).FirstAsync(m => m.Id == movie.Id, ct);
        Assert.NotNull(reloaded.MovieFile);
        Assert.Equal(Qualities.WebDl720.Id, reloaded.MovieFile!.QualityId);
        Assert.True(dl1.Imported);
        Assert.Contains(movieDir, _mediaServers.Paths);
        Assert.NotEmpty(_push.Sent);

        // Upgrade to 1080p Bluray
        var source2 = Path.Combine(dlDir, "The.Matrix.1999.1080p.BluRay.mkv");
        await File.WriteAllBytesAsync(source2, new byte[4096], ct);
        var dl2 = new Download
        {
            InfoHash = "2222222222222222222222222222222222222222",
            Name = "The.Matrix.1999.1080p.BluRay-SPARKS",
            SavePath = dlDir,
            MovieId = movie.Id,
        };
        db.Downloads.Add(dl2);
        await db.SaveChangesAsync(ct);

        _engine.Files.Clear();
        _engine.Files.Add((source2, 4096));
        await importer.ImportAsync(dl2, ct);

        reloaded = await db.Movies.AsNoTracking().Include(m => m.MovieFile).FirstAsync(m => m.Id == movie.Id, ct);
        Assert.Equal(Qualities.Bluray1080.Id, reloaded.MovieFile!.QualityId);
        Assert.True(dl2.Imported);
        Assert.Equal([false, true], _history.Entries.Select(e => e.Notice!.Upgrade));

        // The replaced file is in the recycle bin.
        var recycled = Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName, "bin"), "*", SearchOption.AllDirectories));
        Assert.Equal(2048, new FileInfo(recycled).Length);
        Assert.Equal("The Matrix (1999)", Path.GetFileName(Path.GetDirectoryName(recycled)));
        Assert.Equal(4096, new FileInfo(Assert.Single(Directory.GetFiles(movieDir))).Length);
    }

    [Fact]
    public async Task ImportAsync_unpacks_rar_releases_and_keeps_the_archives()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0 }, ct);
        var movieDir = Path.Combine(_root.FullName, "Heat (1995)");
        var movie = new Movie { TmdbId = 949, Title = "Heat", Year = 1995, Path = movieDir, QualityProfile = new QualityProfile { Name = "HD" } };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);

        var downloads = Path.Combine(_root.FullName, "downloads");
        const string name = "Heat.1995.1080p.BluRay.x264-GRP";
        var volumes = new[] { "grp-heat.rar", "grp-heat.r00" }.Select(f => Path.Combine(downloads, name, f)).ToList();
        var content = Krakarr.Media.Tests.RarFixture.Content(5000);
        Krakarr.Media.Tests.RarFixture.WriteVolumes(volumes, "grp-heat.mkv", content);
        _engine.Files.Clear();
        _engine.Files.AddRange(volumes.Select(v => (v, new FileInfo(v).Length)));
        var download = new Download { InfoHash = new string('7', 40), Name = name, SavePath = downloads, MovieId = movie.Id };
        db.Downloads.Add(download);
        await db.SaveChangesAsync(ct);

        await scope.ServiceProvider.GetRequiredService<MovieImportService>().ImportAsync(download, ct);

        Assert.True(download.Imported, download.ImportMessage);
        Assert.Equal(content, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(movieDir)), ct));
        Assert.Equal(Qualities.Bluray1080.Id, (await db.MovieFiles.SingleAsync(ct)).QualityId);
        Assert.All(volumes, v => Assert.True(File.Exists(v)));
        Assert.Equal([Path.Combine(downloads, name)], Directory.GetDirectories(downloads)); // the unpacked copy is gone
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportAsync_takes_a_single_vob_but_not_part_of_a_split_dvd(bool split)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Path.Combine(_root.FullName, "Movie.2001.DVDRip", "VIDEO_TS");
        Directory.CreateDirectory(folder);
        foreach (var (name, size) in new[] { ("VTS_01_0.VOB", 16), ("VTS_01_1.VOB", 4096), ("VTS_01_2.VOB", 2048) }.Take(split ? 3 : 2))
        {
            var path = Path.Combine(folder, name);
            await File.WriteAllBytesAsync(path, new byte[size], ct);
            _engine.Files.Add((path, size));
        }

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var movie = new Movie { TmdbId = 7, Title = "Movie", Year = 2001, Path = Path.Combine(_root.FullName, "Movie (2001)"), QualityProfile = new QualityProfile { Name = "Any" } };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);
        var download = new Download { InfoHash = "dvd", Name = "Movie.2001.DVDRip", SavePath = _root.FullName, MovieId = movie.Id };
        db.Downloads.Add(download);
        await db.SaveChangesAsync(ct);

        await scope.ServiceProvider.GetRequiredService<MovieImportService>().ImportAsync(download, ct);

        Assert.Equal(!split, download.Imported);
        if (split) Assert.Contains("split over several DVD files", download.ImportMessage);
        else Assert.Equal(4096, (await db.MovieFiles.SingleAsync(ct)).Size);
    }

    [Fact]
    public async Task ImportAsync_fails_when_movie_missing_or_no_video_file()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        await settings.SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0 }, ct);

        var importer = scope.ServiceProvider.GetRequiredService<MovieImportService>();

        var dlMissing = new Download
        {
            InfoHash = "3333333333333333333333333333333333333333",
            Name = "Ghost.Movie.2020.1080p",
            SavePath = _root.FullName,
            MovieId = 999999,
        };
        db.Downloads.Add(dlMissing);
        await db.SaveChangesAsync(ct);
        await importer.ImportAsync(dlMissing, ct);
        Assert.NotNull(dlMissing.ImportMessage);
        Assert.Contains("no longer exists", dlMissing.ImportMessage);

        var profile = new QualityProfile { Name = "HD" };
        var movie = new Movie { TmdbId = 604, Title = "Empty", Year = 2020, Path = _root.FullName, QualityProfile = profile };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);
        var dlNoVideo = new Download
        {
            InfoHash = "4444444444444444444444444444444444444444",
            Name = "Empty.Release.2020",
            SavePath = _root.FullName,
            MovieId = movie.Id,
        };
        db.Downloads.Add(dlNoVideo);
        await db.SaveChangesAsync(ct);
        _engine.Files.Clear();
        await importer.ImportAsync(dlNoVideo, ct);
        Assert.NotNull(dlNoVideo.ImportMessage);
    }

    [Fact]
    public async Task MovieRssSyncTask_grabs_matching_monitored_release()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();

        var profile = new QualityProfile
        {
            Name = "HD",
            CutoffQualityId = Qualities.Bluray1080.Id,
            AllowedQualityIds = [Qualities.WebDl1080.Id, Qualities.Bluray1080.Id],
        };
        var movie = new Movie
        {
            TmdbId = 550,
            ImdbId = "tt0137523",
            Title = "Fight Club",
            Year = 1999,
            Path = Path.Combine(_root.FullName, "Fight Club (1999)"),
            QualityProfile = profile,
            Monitored = true,
            MinimumAvailability = MinimumAvailability.Announced,
            Status = MovieStatus.Released,
        };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);

        _indexerSearch.NextResult = new IndexerSearchResult(
            [
                new ReleaseInfo
                {
                    Guid = "rss-1",
                    Title = "Fight.Club.1999.1080p.BluRay.x264",
                    DownloadUrl = "magnet:?xt=urn:btih:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                    IndexerId = 1,
                    IndexerName = "Idx",
                    Size = 2_000_000_000,
                    Seeders = 10,
                    TmdbId = 550,
                },
            ],
            [],
            []);

        var rss = scope.ServiceProvider.GetRequiredService<MovieRssSyncTask>();
        await rss.ExecuteAsync(ct);

        Assert.Single(_engine.Added);
        Assert.Equal(movie.Id, _engine.Added[0].Options.MovieId);
        Assert.Equal(1, _engine.Added[0].Options.Revision);
    }

    [Fact]
    public async Task Proper_is_grabbed_once_even_when_its_torrent_does_not_name_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await scope.ServiceProvider.GetRequiredService<ISettingsService>()
            .SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0, UseHardlinks = false }, ct);
        var movieDir = Path.Combine(_root.FullName, "Fight Club (1999)");
        Directory.CreateDirectory(movieDir);
        await File.WriteAllBytesAsync(Path.Combine(movieDir, "old.mkv"), new byte[1024], ct);
        var movie = new Movie
        {
            TmdbId = 550, Title = "Fight Club", Year = 1999, Path = movieDir, Monitored = true,
            MinimumAvailability = MinimumAvailability.Announced, Status = MovieStatus.Released,
            QualityProfile = new QualityProfile { Name = "HD", CutoffQualityId = Qualities.Bluray1080.Id, AllowedQualityIds = [Qualities.Bluray1080.Id] },
        };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);
        var old = new MovieFile { MovieId = movie.Id, RelativePath = "old.mkv", QualityId = Qualities.Bluray1080.Id, SceneName = "Fight.Club.1999.1080p.BluRay.x264-GRP", ReleaseGroup = "GRP" };
        db.MovieFiles.Add(old);
        await db.SaveChangesAsync(ct);
        movie.MovieFileId = old.Id;
        await db.SaveChangesAsync(ct);
        _indexerSearch.NextResult = new IndexerSearchResult(
            [new ReleaseInfo { Guid = "p", Title = "Fight.Club.1999.PROPER.1080p.BluRay.x264-NEW", DownloadUrl = "magnet:?xt=urn:btih:BB", IndexerName = "Idx", Size = 2_000_000_000, Seeders = 10, TmdbId = 550 }], [], []);
        var rss = scope.ServiceProvider.GetRequiredService<MovieRssSyncTask>();

        await rss.ExecuteAsync(ct);
        var options = Assert.Single(_engine.Added).Options;
        Assert.Equal(2, options.Revision);

        // The torrent calls itself something else than the indexer did.
        var source = Path.Combine(_root.FullName, "fc.mkv");
        await File.WriteAllBytesAsync(source, new byte[4096], ct);
        _engine.Files.Add((source, 4096));
        var download = new Download
        {
            InfoHash = new string('b', 40), Name = "Fight.Club.1999.1080p.BluRay.x264-NEW", SavePath = _root.FullName, MovieId = movie.Id, Revision = options.Revision,
        };
        db.Downloads.Add(download);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await scope.ServiceProvider.GetRequiredService<MovieImportService>().ImportAsync(await db.Downloads.SingleAsync(ct), ct);
        Assert.Equal(2, (await db.MovieFiles.AsNoTracking().SingleAsync(ct)).Revision);

        await rss.ExecuteAsync(ct);
        Assert.Single(_engine.Added);
    }
}
