using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Downloads.Tests;

public sealed class StallTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Meta = TimeSpan.FromMinutes(60), Progress = TimeSpan.FromHours(24);

    private static TorrentStatus Status(string hash, DownloadState state, long downloaded = 0, int? movieId = 1, int seeds = 0) => new()
    {
        InfoHash = hash, Name = hash, State = state, Downloaded = downloaded, MovieId = movieId, Seeds = seeds,
        Category = "movies", SavePath = "/d", Added = Start,
    };

    [Fact]
    public void Fails_torrents_still_fetching_metadata_after_the_timeout()
    {
        var tracker = new StallTracker();
        Assert.Empty(tracker.Check([Status("a", DownloadState.FetchingMetadata)], Start.AddMinutes(59), Meta, Progress));
        var stalled = Assert.Single(tracker.Check([Status("a", DownloadState.FetchingMetadata)], Start.AddMinutes(60), Meta, Progress));
        Assert.Equal("Download failed: no metadata after 1 hour(s)", stalled.Reason);
        Assert.Empty(tracker.Check([Status("a", DownloadState.FetchingMetadata)], Start.AddMinutes(60), null, Progress)); // 0 = off
    }

    [Fact]
    public void Fails_torrents_without_progress_and_restarts_the_clock_on_progress()
    {
        var tracker = new StallTracker();
        Assert.Empty(tracker.Check([Status("a", DownloadState.Downloading, 100)], Start, Meta, Progress));
        Assert.Empty(tracker.Check([Status("a", DownloadState.Downloading, 200)], Start.AddHours(20), Meta, Progress)); // progress
        Assert.Empty(tracker.Check([Status("a", DownloadState.Downloading, 200)], Start.AddHours(43), Meta, Progress));
        var stalled = Assert.Single(tracker.Check([Status("a", DownloadState.Downloading, 200)], Start.AddHours(44), Meta, Progress));
        Assert.Equal("Download failed: stalled (no seeds and no progress for 24 hour(s))", stalled.Reason);
        Assert.Equal(0, tracker.Count); // reported once, then forgotten
    }

    [Fact]
    public void Ignores_paused_queued_manual_and_failed_downloads_and_prunes_gone_torrents()
    {
        var tracker = new StallTracker();
        var statuses = new List<TorrentStatus>
        {
            Status("paused", DownloadState.Paused),
            Status("queued", DownloadState.Queued),
            Status("manual", DownloadState.Downloading, movieId: null),
            Status("failed", DownloadState.Downloading) with { ImportMessage = "Import failed" },
            Status("done", DownloadState.Downloading) with { CompletedAt = Start },
            Status("live", DownloadState.Downloading, 5, seeds: 3),
        };
        tracker.Check(statuses, Start, Meta, Progress);
        Assert.Equal(1, tracker.Count);
        var stalled = Assert.Single(tracker.Check(statuses, Start.AddDays(2), Meta, Progress));
        Assert.Equal("live", stalled.Status.InfoHash);
        Assert.Contains("(no progress for", stalled.Reason);

        tracker.Check([Status("other", DownloadState.Downloading)], Start.AddDays(3), Meta, Progress);
        tracker.Check([], Start.AddDays(3), Meta, Progress);
        Assert.Equal(0, tracker.Count);
    }
}

public sealed class FailedDownloadsTests : IAsyncLifetime
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeEngine _engine = new();
    private readonly Commands _commands = new();
    private readonly Clock _clock = new();
    private ServiceProvider _services = null!;

    private sealed class FakeEngine : ITorrentEngine
    {
        public List<TorrentStatus> Statuses { get; } = [];
        public List<(string Hash, bool DeleteData)> Removed { get; } = [];
        public Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Download> AddTorrentAsync(byte[] torrentData, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PauseAsync(string infoHash) => Task.CompletedTask;
        public Task ResumeAsync(string infoHash) => Task.CompletedTask;

        public Task RemoveAsync(string infoHash, bool deleteData)
        {
            Removed.Add((infoHash, deleteData));
            return Task.CompletedTask;
        }

        public IReadOnlyList<TorrentStatus> GetStatuses() => Statuses;
        public Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string infoHash, CancellationToken ct = default) => throw new NotSupportedException();
        public void MarkImported(string infoHash) { }
        public Task<TorrentDetails?> GetDetailsAsync(string infoHash, CancellationToken ct = default) => Task.FromResult<TorrentDetails?>(null);
    }

    private sealed class Commands : ICommandQueue
    {
        public List<string> Names { get; } = [];
        public IReadOnlyList<CommandInfo> Recent => [];

        public CommandInfo Enqueue(string name, Func<IServiceProvider, CancellationToken, Task<string?>> work)
        {
            Names.Add(name);
            return new CommandInfo { Name = name };
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddSingleton<ITorrentEngine>(_engine);
        services.AddSingleton<ICommandQueue>(_commands);
        services.AddSingleton<IEventHub, NullEventHub>();
        services.AddSingleton<Krakarr.Core.Push.IPushNotifier, Krakarr.Core.Push.NullPushNotifier>();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<StallTracker>();
        services.AddScoped<FailedDownloads>();
        services.AddScoped<StalledDownloadTask>();
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.QualityProfiles.Add(new QualityProfile { Name = "HD" });
        await db.SaveChangesAsync();
        db.Movies.Add(new Movie { Id = 5, TmdbId = 5, Title = "Alien", Path = "/m/Alien", QualityProfileId = 1 });
        db.Downloads.Add(new Download { InfoHash = Hash, Name = "Alien.1979.1080p.BluRay-FAKE", SavePath = "/d", MovieId = 5, IndexerName = "Tracker" });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private TorrentStatus Status(DownloadState state) => new()
    {
        Id = 1, InfoHash = Hash, Name = "Alien.1979.1080p.BluRay-FAKE", State = state, MovieId = 5, Category = "movies", SavePath = "/d",
        Added = _clock.Now,
    };

    [Fact]
    public async Task Stalled_download_is_failed_blocklisted_removed_and_searched_again()
    {
        _engine.Statuses.Add(Status(DownloadState.FetchingMetadata));
        _clock.Now += TimeSpan.FromMinutes(61);
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<StalledDownloadTask>().ExecuteAsync(TestContext.Current.CancellationToken);
        }

        using var check = _services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var download = await db.Downloads.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Download failed: no metadata after 1 hour(s)", download.ImportMessage);
        var history = await db.History.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal((HistoryEventType.DownloadFailed, 5, "Tracker"), (history.EventType, history.MovieId, history.Indexer));
        var entry = await db.Blocklist.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal((Hash, 5, "Tracker"), (entry.InfoHash, entry.MovieId, entry.Indexer));
        Assert.Equal([(Hash, true)], _engine.Removed);
        Assert.Single(_commands.Names);

        var blocklist = await FailedDownloads.ForMovieAsync(db, 5, TestContext.Current.CancellationToken);
        Assert.True(blocklist.IsBlocked(new ReleaseInfo { Title = "Anything", Guid = "g", InfoHash = Hash.ToUpperInvariant() }));
        Assert.Equal(0, (await FailedDownloads.ForMovieAsync(db, 6, TestContext.Current.CancellationToken)).Count);
    }

    [Fact]
    public async Task Stall_checks_are_off_at_zero_and_a_release_is_blocklisted_only_once()
    {
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(
                new AutomationSettings { StalledMetadataMinutes = 0, StalledHours = 0, RedownloadFailed = false }, TestContext.Current.CancellationToken);
        }

        _engine.Statuses.Add(Status(DownloadState.FetchingMetadata));
        _clock.Now += TimeSpan.FromDays(3);
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<StalledDownloadTask>().ExecuteAsync(TestContext.Current.CancellationToken);
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().History.ToListAsync(TestContext.Current.CancellationToken));
        }

        // Removed by the user: the torrent goes even with redownload off, but no search is queued.
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var failed = scope.ServiceProvider.GetRequiredService<FailedDownloads>();
            var download = await db.Downloads.SingleAsync(TestContext.Current.CancellationToken);
            await failed.MarkFailedAsync(download, BlocklistEndpoints.ManualReason, byUser: true, TestContext.Current.CancellationToken);
            await failed.BlocklistAsync(download, "again", ct: TestContext.Current.CancellationToken);
            Assert.Equal(1, await db.Blocklist.CountAsync(TestContext.Current.CancellationToken));
        }

        Assert.Equal([(Hash, true)], _engine.Removed); // only the user's removal; the second call keeps the torrent
        Assert.Empty(_commands.Names);
    }
}
