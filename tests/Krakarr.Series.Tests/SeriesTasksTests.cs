using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Core.MediaServers;
using Krakarr.Core.Metadata;
using Krakarr.Core.Push;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Krakarr.Media.Files;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Series.Tests;

public sealed class SeriesTasksTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-series-tasks");
    private readonly FakeDownloadService _downloads = new();
    private readonly FakeIndexerSearch _indexerSearch = new();
    private ServiceProvider _services = null!;

    private sealed class StubEngine : ITorrentEngine
    {
        public Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Download> AddTorrentAsync(byte[] d, AddTorrentOptions o, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PauseAsync(string h) => Task.CompletedTask;
        public Task ResumeAsync(string h) => Task.CompletedTask;
        public Task RemoveAsync(string h, bool del) => Task.CompletedTask;
        public IReadOnlyList<TorrentStatus> GetStatuses() => [];
        public Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string h, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<(string, long)>>([]);
        public void MarkImported(string h) { }
        public Task<TorrentDetails?> GetDetailsAsync(string h, CancellationToken ct = default) => Task.FromResult<TorrentDetails?>(null);
    }

    private sealed class FakeIndexerSearch : IIndexerSearchService
    {
        public IndexerSearchResult NextResult { get; set; } = new([], [], []);
        public Task<IndexerSearchResult> SearchAsync(SearchCriteria criteria, IReadOnlyCollection<int>? indexerIds = null, CancellationToken ct = default) =>
            Task.FromResult(NextResult);
        public Task<IndexerSearchRun> StartAsync(SearchCriteria criteria, IReadOnlyCollection<int>? indexerIds = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDownloadService : IDownloadService
    {
        public List<(ReleaseInfo Release, AddTorrentOptions Options)> Grabbed { get; } = [];
        public Task<Download> GrabAsync(ReleaseInfo release, AddTorrentOptions options, CancellationToken ct = default)
        {
            Grabbed.Add((release, options));
            return Task.FromResult(new Download
            {
                InfoHash = Guid.NewGuid().ToString("N"),
                Name = release.Title,
                SavePath = "/unused",
                SeriesId = options.SeriesId,
                IndexerName = options.IndexerName,
            });
        }
    }

    private sealed class NullCommands : ICommandQueue
    {
        public IReadOnlyList<CommandInfo> Recent => [];
        public CommandInfo Enqueue(string name, Func<IServiceProvider, CancellationToken, Task<string?>> work) => new() { Name = name };
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddSingleton<IEventHub, NullEventHub>();
        services.AddSingleton<ITorrentEngine>(new StubEngine());
        services.AddSingleton<IMediaServerNotifier, NullMediaServerNotifier>();
        services.AddSingleton<IPushNotifier, NullPushNotifier>();
        services.AddSingleton<ICommandQueue, NullCommands>();
        services.AddSingleton<IIndexerSearchService>(_indexerSearch);
        services.AddSingleton<IDownloadService>(_downloads);
        services.AddSingleton<IFileTransfer, FileTransfer>();
        services.AddSingleton<IConfiguration>(config);
        services.AddKrakarrSeries();
        services.AddSingleton<SeriesSourceDirectory>(new FakeSourceDirectory());
        services.AddSingleton<SceneMappingDirectory>(new FakeSceneMappingDirectory());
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
    public async Task SeriesRssSyncTask_grabs_matching_monitored_episode()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();

        var rss = scope.ServiceProvider.GetRequiredService<SeriesRssSyncTask>();
        // No monitored series -> returns cleanly
        await rss.ExecuteAsync(ct);
        Assert.Empty(_downloads.Grabbed);

        var profile = new QualityProfile
        {
            Name = "HD",
            CutoffQualityId = Qualities.Bluray1080.Id,
            AllowedQualityIds = [Qualities.WebDl1080.Id, Qualities.Bluray1080.Id],
        };
        var series = new Core.Domain.Series
        {
            TvdbId = 81189,
            TmdbId = 1396,
            Title = "Breaking Bad",
            MetadataTitle = "Breaking Bad",
            Year = 2008,
            Path = Path.Combine(_root.FullName, "Breaking Bad"),
            QualityProfile = profile,
            Monitored = true,
            LibraryId = 2,
            Seasons = [new Season { SeasonNumber = 1, Monitored = true }],
            Episodes =
            [
                new Episode
                {
                    SeasonNumber = 1,
                    EpisodeNumber = 1,
                    Title = "Pilot",
                    Monitored = true,
                    AirDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-30)),
                },
            ],
        };
        db.Series.Add(series);
        await db.SaveChangesAsync(ct);

        _indexerSearch.NextResult = new IndexerSearchResult(
            [
                new ReleaseInfo
                {
                    Guid = "ep-1",
                    Title = "Breaking.Bad.S01E01.1080p.BluRay.x264",
                    DownloadUrl = "magnet:?xt=urn:btih:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
                    IndexerId = 1,
                    IndexerName = "Idx",
                    Size = 1_500_000_000,
                    Seeders = 15,
                    TvdbId = 81189,
                },
            ],
            [],
            []);

        await rss.ExecuteAsync(ct);

        Assert.Single(_downloads.Grabbed);
        Assert.Equal(series.Id, _downloads.Grabbed[0].Options.SeriesId);
    }

    [Theory]
    [InlineData(EpisodeNumbering.Library, EpisodeNumbering.Daily, 1)]
    [InlineData(EpisodeNumbering.Daily, EpisodeNumbering.Standard, 1)]
    [InlineData(EpisodeNumbering.Library, EpisodeNumbering.Standard, 0)]
    public async Task Rss_and_manual_downloads_map_dated_releases_of_daily_series(EpisodeNumbering numbering, EpisodeNumbering library, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var aired = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-3));
        var series = new Core.Domain.Series
        {
            Title = "Late Show", MetadataTitle = "Late Show", Year = 1996, Path = Path.Combine(_root.FullName, "Late Show"), Monitored = true, Numbering = numbering,
            QualityProfile = new QualityProfile { Name = "HD", CutoffQualityId = Qualities.WebDl1080.Id, AllowedQualityIds = [Qualities.WebDl1080.Id] },
            Library = new Library { Name = "Talk shows", MediaType = MediaType.Series, DefaultNumbering = library },
            Seasons = [new Season { SeasonNumber = 29, Monitored = true }],
            Episodes = [.. Enumerable.Range(1, 3).Select(n => new Episode { SeasonNumber = 29, EpisodeNumber = n, Monitored = true, AirDate = aired.AddDays(n - 2) })],
        };
        db.Series.Add(series);
        await db.SaveChangesAsync(ct);
        var wanted = series.Episodes.Single(e => e.AirDate == aired).Id;
        var name = $"Late.Show.{aired:yyyy.MM.dd}.Guest.1080p.WEB-DL.H264-GRP";

        _indexerSearch.NextResult = new IndexerSearchResult(
            [new ReleaseInfo { Guid = "daily", Title = name, DownloadUrl = "magnet:?xt=urn:btih:CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", IndexerId = 1, IndexerName = "Idx", Size = 1_500_000_000, Seeders = 5 }],
            [], []);
        await scope.ServiceProvider.GetRequiredService<SeriesRssSyncTask>().ExecuteAsync(ct);
        Assert.Equal(expected, _downloads.Grabbed.Count);
        if (expected > 0) Assert.Equal([wanted], _downloads.Grabbed[0].Options.EpisodeIds);

        db.ChangeTracker.Clear();
        var download = new Download { InfoHash = new string('D', 40), Name = name, SavePath = _root.FullName, MediaType = MediaType.Series, SeriesId = series.Id };
        db.Downloads.Add(download);
        await db.SaveChangesAsync(ct);
        var linker = new SeriesDownloadLinker(db, scope.ServiceProvider.GetRequiredService<Krakarr.Core.Events.IEventHub>(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SeriesDownloadLinker>.Instance);
        await linker.OnAddedAsync(download, ct);
        var linked = (await db.Downloads.AsNoTracking().SingleAsync(d => d.InfoHash == download.InfoHash, ct)).EpisodeIds;
        Assert.Equal(expected > 0 ? [wanted] : [], linked);
    }
}
