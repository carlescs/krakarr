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
    private readonly FakeEngine _engine = new();
    private readonly FakeIndexerSearch _indexerSearch = new();
    private ServiceProvider _services = null!;

    private sealed class FakeEngine : ITorrentEngine
    {
        public List<(string Uri, AddTorrentOptions Options)> Added { get; } = [];
        public Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default)
        {
            Added.Add((magnetUri, options));
            return Task.FromResult(new Download
            {
                InfoHash = Guid.NewGuid().ToString("N"),
                Name = "Episode",
                SavePath = Path.GetTempPath(),
                SeriesId = options.SeriesId,
                IndexerName = options.IndexerName,
            });
        }
        public Task<Download> AddTorrentAsync(byte[] torrentData, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PauseAsync(string infoHash) => Task.CompletedTask;
        public Task ResumeAsync(string infoHash) => Task.CompletedTask;
        public Task RemoveAsync(string infoHash, bool deleteData) => Task.CompletedTask;
        public IReadOnlyList<TorrentStatus> GetStatuses() => [];
        public Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string infoHash, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string Path, long Length)>>([]);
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
        services.AddSingleton<ITorrentEngine>(_engine);
        services.AddSingleton<IMediaServerNotifier, NullMediaServerNotifier>();
        services.AddSingleton<IPushNotifier, NullPushNotifier>();
        services.AddSingleton<ICommandQueue, NullCommands>();
        services.AddSingleton<IIndexerSearchService>(_indexerSearch);
        services.AddSingleton<IDownloadService>(new FakeDownloadService(_engine));
        services.AddSingleton<IFileTransfer, FileTransfer>();
        services.AddSingleton<IConfiguration>(config);
        services.AddKrakarrSeries(config);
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
        Assert.Empty(_engine.Added);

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

        Assert.Single(_engine.Added);
        Assert.Equal(series.Id, _engine.Added[0].Options.SeriesId);
    }
}
