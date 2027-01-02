using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Krakarr.Media;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Series.Tests;

/// <summary>Runs the real import pipeline against an in-memory database and real files on disk.</summary>
public sealed class SeriesImportTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-series");
    private readonly FakeEngine _engine = new();
    private ServiceProvider _services = null!;
    private readonly RecordingNotifier _mediaServers = new();
    private readonly RecordingPush _push = new();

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

    private sealed class RecordingPush : Krakarr.Core.Push.IPushNotifier
    {
        public List<Krakarr.Core.Push.PushMessage> Sent { get; } = [];
        public void Send(Krakarr.Core.Push.PushMessage message) => Sent.Add(message);
    }

    private sealed class FakeEngine : ITorrentEngine
    {
        public List<(string Path, long Length)> Files { get; } = [];
        public List<(string InfoHash, bool DeleteData)> Removed { get; } = [];
        public Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Download> AddTorrentAsync(byte[] torrentData, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PauseAsync(string infoHash) => Task.CompletedTask;
        public Task ResumeAsync(string infoHash) => Task.CompletedTask;
        public Task RemoveAsync(string infoHash, bool deleteData)
        {
            Removed.Add((infoHash, deleteData));
            return Task.CompletedTask;
        }

        public IReadOnlyList<TorrentStatus> GetStatuses() => [];
        public Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string infoHash, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string Path, long Length)>>(Files);
        public void MarkImported(string infoHash) { }
        public Task<TorrentDetails?> GetDetailsAsync(string infoHash, CancellationToken ct = default) => Task.FromResult<TorrentDetails?>(null);
    }

    private sealed class RecordingCommands : Krakarr.Core.Jobs.ICommandQueue
    {
        public List<(string Name, Func<IServiceProvider, CancellationToken, Task<string?>> Work)> Queued { get; } = [];
        public IReadOnlyList<Krakarr.Core.Jobs.CommandInfo> Recent => [];

        public Krakarr.Core.Jobs.CommandInfo Enqueue(string name, Func<IServiceProvider, CancellationToken, Task<string?>> work)
        {
            Queued.Add((name, work));
            return new Krakarr.Core.Jobs.CommandInfo { Name = name };
        }
    }

    private sealed class RecordingSearch : IFailedDownloadSearch
    {
        public List<FailedDownloadTarget> Targets { get; } = [];

        public Task<string?> SearchAsync(FailedDownloadTarget target, CancellationToken ct = default)
        {
            Targets.Add(target);
            return Task.FromResult<string?>("searched");
        }
    }

    private readonly RecordingCommands _commands = new();
    private readonly RecordingSearch _search = new();

    private sealed class Unused : ISeriesMetadata, IIndexerSearchService, IDownloadService
    {
        public Task<IReadOnlyList<SeriesLookup>> SearchAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> UsesTvdbOrderAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeriesInfo> GetSeriesAsync(SeriesIds ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IndexerSearchResult> SearchAsync(SearchCriteria criteria, IReadOnlyCollection<int>? indexerIds = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IndexerSearchRun> StartAsync(SearchCriteria criteria, IReadOnlyCollection<int>? indexerIds = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Download> GrabAsync(ReleaseInfo release, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddKrakarrMedia();
        var unused = new Unused();
        services.AddSingleton<ISeriesMetadata>(unused);
        services.AddSingleton<SceneMappingDirectory>(new FakeSceneMappingDirectory());
        services.AddSingleton<IIndexerSearchService>(unused);
        services.AddSingleton<IDownloadService>(unused);
        services.AddSingleton<ITorrentEngine>(_engine);
        services.AddSingleton<IEventHub>(_history);
        services.AddSingleton<Krakarr.Core.MediaServers.IMediaServerNotifier>(_mediaServers);
        services.AddSingleton<Krakarr.Core.Push.IPushNotifier>(_push);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<SeriesService>();
        services.AddScoped<SeriesImportService>();
        services.AddSingleton<Krakarr.Core.Jobs.ICommandQueue>(_commands);
        services.AddSingleton<IFailedDownloadSearch>(_search);
        services.AddScoped<FailedDownloads>();
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var profile = new QualityProfile { Name = "HD", AllowedQualityIds = [Qualities.WebDl1080.Id, Qualities.Bluray1080.Id], CutoffQualityId = Qualities.Bluray1080.Id };
        db.QualityProfiles.Add(profile);
        var series = new Core.Domain.Series { TmdbId = 1, Title = "Test Show", Year = 2021, Path = Path.Combine(_root.FullName, "tv", "Test Show (2021)"), QualityProfile = profile };
        for (var e = 1; e <= 3; e++)
            series.Episodes.Add(new Episode { SeasonNumber = 1, EpisodeNumber = e, Title = $"Chapter {e}", AirDate = new DateOnly(2021, 1, e) });
        series.Seasons.Add(new Season { SeasonNumber = 1 });
        db.Series.Add(series);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        _root.Delete(true);
    }

    private void WriteFile(string relative, int bytes = 2048)
    {
        var path = Path.Combine(_root.FullName, "downloads", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        _engine.Files.Add((path, bytes));
    }

    private async Task<Download> AddDownloadAsync(string name, int qualityId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var download = new Download
        {
            InfoHash = Guid.NewGuid().ToString("N"), Name = name, SavePath = Path.Combine(_root.FullName, "downloads"), SeriesId = 1,
            EpisodeIds = [1, 2, 3], QualityId = qualityId, CompletedAt = DateTimeOffset.UtcNow,
        };
        db.Downloads.Add(download);
        await db.SaveChangesAsync();
        return download;
    }

    private async Task RunImportAsync()
    {
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SeriesImportService>().ExecuteAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Unpacks_a_season_of_rar_sets()
    {
        var ct = TestContext.Current.CancellationToken;
        var downloads = Path.Combine(_root.FullName, "downloads");
        const string name = "Test.Show.S01.1080p.WEB-DL-GRP";
        for (var e = 1; e <= 2; e++)
        {
            var archive = Path.Combine(downloads, name, $"Test.Show.S01E0{e}.1080p.WEB-DL-GRP", $"grp-s01e0{e}.rar");
            Krakarr.Media.Tests.RarFixture.Write(archive, ($"test.show.s01e0{e}.1080p.web-grp.mkv", new byte[1000 + e]));
            _engine.Files.Add((archive, new FileInfo(archive).Length));
        }

        await AddDownloadAsync(name, Qualities.WebDl1080.Id);
        await RunImportAsync();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var download = await db.Downloads.SingleAsync(ct);
        Assert.True(download.Imported, download.ImportMessage);
        Assert.Equal([1001L, 1002L], await db.EpisodeFiles.OrderBy(f => f.Size).Select(f => f.Size).ToListAsync(ct));
        Assert.Equal([Path.Combine(downloads, name)], Directory.GetDirectories(downloads));
    }

    [Fact]
    public async Task Blocklists_a_corrupt_archive()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteFile("Test.Show.S01E01.1080p.WEB-DL-GRP/grp.rar");
        await AddDownloadAsync("Test.Show.S01E01.1080p.WEB-DL-GRP", Qualities.WebDl1080.Id);
        await RunImportAsync();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        Assert.StartsWith("Import failed: archive grp.rar is corrupt", (await db.Downloads.SingleAsync(ct)).ImportMessage, StringComparison.Ordinal);
        Assert.Single(await db.Blocklist.ToListAsync(ct));
    }

    /// <summary>Numbers the episodes absolutely and, when asked, moves the show into an anime library.</summary>
    private async Task UseAbsoluteNumbersAsync(bool anime)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var ct = TestContext.Current.CancellationToken;
        await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0 }, ct);
        await db.Episodes.ExecuteUpdateAsync(s => s.SetProperty(e => e.AbsoluteNumber, e => e.EpisodeNumber), ct);
        if (!anime) return;
        var library = new Library { Name = "Anime", MediaType = MediaType.Series, Icon = "torii", DefaultNumbering = EpisodeNumbering.Absolute };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);
        await db.Series.ExecuteUpdateAsync(s => s.SetProperty(x => x.LibraryId, library.Id), ct);
    }

    [Fact]
    public async Task Imports_absolute_numbered_files_into_anime_libraries()
    {
        await UseAbsoluteNumbersAsync(anime: true);
        const string name = "[SubsPlease] Test Show - 02 (1080p) [ABCD1234]";
        WriteFile($"{name}.mkv");
        await AddDownloadAsync(name, Qualities.WebDl1080.Id);

        await RunImportAsync();

        using var check = _services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var imported = await db.Episodes.Where(e => e.EpisodeFileId != null).Select(e => e.EpisodeNumber).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal([2], imported);
        Assert.True((await db.Downloads.SingleAsync(TestContext.Current.CancellationToken)).Imported);
    }

    [Theory]
    [InlineData(EpisodeNumbering.Daily)]
    [InlineData(EpisodeNumbering.Standard)]
    public async Task Imports_dated_files_only_into_daily_series(EpisodeNumbering numbering)
    {
        await UseAbsoluteNumbersAsync(anime: false); // also allows tiny files
        var ct = TestContext.Current.CancellationToken;
        using (var scope = _services.CreateScope())
        {
            var setup = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            await setup.Series.ExecuteUpdateAsync(s => s.SetProperty(x => x.Numbering, numbering), ct);
            await setup.Episodes.Where(e => e.EpisodeNumber == 2).ExecuteUpdateAsync(s => s.SetProperty(e => e.AirDate, new DateOnly(2024, 3, 15)), ct);
        }

        const string name = "Test.Show.2024.03.15.Guest.Name.1080p.WEB-DL.H264-GRP";
        WriteFile($"{name}.mkv");
        await AddDownloadAsync(name, Qualities.WebDl1080.Id);
        await RunImportAsync();

        using var check = _services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        if (numbering == EpisodeNumbering.Standard)
        {
            Assert.False(await db.EpisodeFiles.AnyAsync(ct));
            Assert.Contains("could not determine the episode", (await db.Downloads.SingleAsync(ct)).ImportMessage);
            return;
        }

        Assert.Equal([2], await db.Episodes.Where(e => e.EpisodeFileId != null).Select(e => e.EpisodeNumber).ToListAsync(ct));
        var file = await db.EpisodeFiles.SingleAsync(ct);
        Assert.Contains("Test Show - 2024-03-15 - S01E02", file.RelativePath);
        Assert.Equal(name, file.SceneName);
    }

    [Fact]
    public async Task Other_libraries_do_not_import_absolute_numbered_files()
    {
        await UseAbsoluteNumbersAsync(anime: false);
        const string name = "[SubsPlease] Test Show - 02 (1080p) [ABCD1234]";
        WriteFile($"{name}.mkv");
        await AddDownloadAsync(name, Qualities.WebDl1080.Id);

        await RunImportAsync();

        using var check = _services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        Assert.False(await db.EpisodeFiles.AnyAsync(TestContext.Current.CancellationToken));
        Assert.Contains("could not determine the episode", (await db.Downloads.SingleAsync(TestContext.Current.CancellationToken)).ImportMessage);
    }

    [Fact]
    public async Task Imports_a_season_pack_into_season_folder_with_hardlinks()
    {
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>()
                .SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0 }, TestContext.Current.CancellationToken);
        }

        const string pack = "Test.Show.S01.1080p.WEB-DL.x264-KRK";
        WriteFile($"{pack}/Test.Show.S01E01.1080p.WEB-DL.x264-KRK.mkv");
        WriteFile($"{pack}/Test.Show.S01E02.1080p.WEB-DL.x264-KRK.mkv");
        WriteFile($"{pack}/Test.Show.S01E03.1080p.WEB-DL.x264-KRK.mkv");
        WriteFile($"{pack}/Sample/test.show.s01e01.sample.mkv", 100);
        WriteFile($"{pack}/Test.Show.S01.nfo", 10);
        await AddDownloadAsync(pack, Qualities.WebDl1080.Id);

        await RunImportAsync();

        using var check = _services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var episodes = await db.Episodes.Include(e => e.EpisodeFile).OrderBy(e => e.EpisodeNumber).ToListAsync(TestContext.Current.CancellationToken);
        Assert.All(episodes, e => Assert.NotNull(e.EpisodeFile));
        Assert.Equal(Path.Combine("Season 01", "Test Show - S01E02 - Chapter 2 [WEBDL-1080p].mkv"), episodes[1].EpisodeFile!.RelativePath);
        var series = await db.Series.SingleAsync(TestContext.Current.CancellationToken);
        Assert.True(File.Exists(Path.Combine(series.Path, episodes[0].EpisodeFile!.RelativePath)));
        Assert.Equal(3, await db.EpisodeFiles.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Test.Show.S01E02.1080p.WEB-DL.x264-KRK", episodes[1].EpisodeFile!.SceneName); // per-file name, not the pack name
        var download = await db.Downloads.SingleAsync(TestContext.Current.CancellationToken);
        Assert.True(download.Imported);
        var history = await db.History.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HistoryEventType.Imported, history.EventType);
        Assert.StartsWith("Imported S01E01E02E03", history.Message);
        // One season folder for media servers to rescan, however many episodes landed in it.
        Assert.Equal([Path.Combine(series.Path, "Season 01")], _mediaServers.Paths.Distinct());
        // Followers and staff hear about it once, for the whole pack.
        var push = Assert.Single(_push.Sent);
        Assert.Equal(Krakarr.Core.Push.PushKind.Imported, push.Kind);
        Assert.Equal("Test Show", push.Title);
        Assert.Equal("S01E01E02E03 downloaded in WEBDL-1080p", push.Body);
        Assert.Equal($"/series/{series.Id}", push.Link);
        Assert.Equal(series.Id, push.SeriesId);
        Assert.Equal(new HistoryNotice(Upgrade: false, Episodes: "S01E01E02E03"), Assert.Single(_history.Entries).Notice);
    }

    [Fact]
    public async Task Files_of_a_proper_pack_are_propers_even_if_their_names_do_not_say_so()
    {
        var ct = TestContext.Current.CancellationToken;
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0 }, ct);
        }

        const string pack = "Test.Show.S01.PROPER.1080p.WEB-DL.x264-KRK";
        WriteFile($"{pack}/Test.Show.S01E01.1080p.WEB-DL.x264-KRK.mkv");
        WriteFile($"{pack}/Test.Show.S01E02.REPACK2.1080p.WEB-DL.x264-KRK.mkv");
        await AddDownloadAsync(pack, Qualities.WebDl1080.Id);

        await RunImportAsync();

        using var check = _services.CreateScope();
        var files = await check.ServiceProvider.GetRequiredService<KrakarrDbContext>().EpisodeFiles.OrderBy(f => f.RelativePath).ToListAsync(ct);
        Assert.Equal([2, 3], files.Select(f => f.Revision));
    }

    [Fact]
    public async Task Upgrade_replaces_old_file_and_worse_quality_is_skipped()
    {
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>()
                .SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0 }, TestContext.Current.CancellationToken);
        }

        WriteFile("Test.Show.S01E01.1080p.WEB-DL.x264-KRK.mkv");
        await AddDownloadAsync("Test.Show.S01E01.1080p.WEB-DL.x264-KRK", Qualities.WebDl1080.Id);
        await RunImportAsync();

        _engine.Files.Clear();
        WriteFile("Test.Show.S01E01.1080p.BluRay.x264-KRK.mkv");
        await AddDownloadAsync("Test.Show.S01E01.1080p.BluRay.x264-KRK", Qualities.Bluray1080.Id);
        await RunImportAsync();

        using (var check = _services.CreateScope())
        {
            var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var file = await db.EpisodeFiles.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(Qualities.Bluray1080.Id, file.QualityId);
            var seasonDir = Path.Combine((await db.Series.SingleAsync(TestContext.Current.CancellationToken)).Path, "Season 01");
            Assert.Equal(["Test Show - S01E01 - Chapter 1 [Bluray-1080p].mkv"], Directory.GetFiles(seasonDir).Select(Path.GetFileName));
        }

        _engine.Files.Clear();
        WriteFile("Test.Show.S01E01.1080p.WEB-DL.x264-OLD.mkv");
        await AddDownloadAsync("Test.Show.S01E01.1080p.WEB-DL.x264-OLD", Qualities.WebDl1080.Id);
        await RunImportAsync();

        using var final = _services.CreateScope();
        var finalDb = final.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var last = await finalDb.Downloads.OrderBy(d => d.Id).LastAsync(TestContext.Current.CancellationToken);
        Assert.False(last.Imported);
        Assert.Contains("existing file is better", last.ImportMessage);

        // New, then an upgrade, then a failure.
        Assert.Equal([HistoryEventType.Imported, HistoryEventType.Imported, HistoryEventType.DownloadFailed], _history.Entries.Select(e => e.EventType));
        Assert.Equal([false, true, null], _history.Entries.Select(e => e.Notice?.Upgrade));
    }

    [Fact]
    public async Task Upgrade_moves_the_old_file_to_the_recycle_bin_even_when_the_name_stays_the_same()
    {
        var ct = TestContext.Current.CancellationToken;
        var bin = Path.Combine(_root.FullName, "bin");
        string seriesPath;
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(
                new MediaManagementSettings { MinimumVideoFileSizeMb = 0, EpisodeFileFormat = "S{Season}E{Episode}", RecycleBinPath = bin }, ct);
            seriesPath = (await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Series.SingleAsync(ct)).Path;
        }

        // On disk but unknown to the library: the first import takes its name.
        var seasonDir = Path.Combine(seriesPath, "Season 01");
        Directory.CreateDirectory(seasonDir);
        await File.WriteAllBytesAsync(Path.Combine(seasonDir, "S01E01.mkv"), new byte[1024], ct);

        WriteFile("Test.Show.S01E01.1080p.WEB-DL.x264-KRK.mkv", 2048);
        await AddDownloadAsync("Test.Show.S01E01.1080p.WEB-DL.x264-KRK", Qualities.WebDl1080.Id);
        await RunImportAsync();
        _engine.Files.Clear();
        WriteFile("Test.Show.S01E01.1080p.BluRay.x264-KRK.mkv", 4096);
        await AddDownloadAsync("Test.Show.S01E01.1080p.BluRay.x264-KRK", Qualities.Bluray1080.Id);
        await RunImportAsync();

        Assert.Equal(4096, new FileInfo(Assert.Single(Directory.GetFiles(seasonDir))).Length);
        var binned = Path.Combine(Assert.Single(Directory.GetDirectories(bin)), "Test Show (2021)", "Season 01");
        Assert.Equal([1024, 2048], Directory.GetFiles(binned).Select(f => new FileInfo(f).Length).Order());
    }

    [Fact]
    public async Task Upgrade_deletes_untracked_copies_of_the_same_episode()
    {
        var ct = TestContext.Current.CancellationToken;
        string seriesPath;
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0 }, ct);
            seriesPath = (await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Series.SingleAsync(ct)).Path;
        }

        // Files on disk the library never linked: an older copy of E01, a two-episode file and a copy of another episode.
        var seasonDir = Path.Combine(seriesPath, "Season 01");
        Directory.CreateDirectory(seasonDir);
        await File.WriteAllBytesAsync(Path.Combine(seasonDir, "Test Show - S01E01 - Chapter 1.mkv"), new byte[1024], ct);
        await File.WriteAllTextAsync(Path.Combine(seasonDir, "Test Show - S01E01 - Chapter 1.en.srt"), "1", ct);
        await File.WriteAllBytesAsync(Path.Combine(seasonDir, "Test Show - S01E01E02.mkv"), new byte[1024], ct);
        await File.WriteAllBytesAsync(Path.Combine(seasonDir, "Test Show - S01E03 - Chapter 3.mkv"), new byte[1024], ct);

        WriteFile("Test.Show.S01E01.2160p.WEB-DL.x265-KRK.mkv");
        await AddDownloadAsync("Test.Show.S01E01.2160p.WEB-DL.x265-KRK", Qualities.WebDl2160.Id);
        await RunImportAsync();

        Assert.Equal(
            ["Test Show - S01E01 - Chapter 1 [WEBDL-2160p].mkv", "Test Show - S01E01E02.mkv", "Test Show - S01E03 - Chapter 3.mkv"],
            Directory.GetFiles(seasonDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        using var check = _services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var deleted = await db.History.Where(h => h.EventType == HistoryEventType.FileDeleted).SingleAsync(ct);
        Assert.Equal(Path.Combine("Season 01", "Test Show - S01E01 - Chapter 1.mkv"), deleted.SourceTitle);
    }

    [Fact]
    public async Task Fails_when_files_cannot_be_mapped()
    {
        WriteFile("Random.Video.Name.mkv");
        WriteFile("Another.Video.mkv");
        await AddDownloadAsync("Test.Show.S01.1080p.WEB-DL.x264-KRK", Qualities.WebDl1080.Id);
        await RunImportAsync();

        using var check = _services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var download = await db.Downloads.SingleAsync(TestContext.Current.CancellationToken);
        Assert.False(download.Imported);
        Assert.Contains("could not determine the episode", download.ImportMessage);
        Assert.Equal(0, await db.EpisodeFiles.CountAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Copies a real 2-second clip (HEVC 1920x800 HDR10, Spanish + English audio) into the download.</summary>
    private void CopyFixture(string relative)
    {
        var path = Path.Combine(_root.FullName, "downloads", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "hdr10-hevc.mkv"), path);
        _engine.Files.Add((path, new FileInfo(path).Length));
    }

    [Fact]
    public async Task Reads_media_info_on_import_and_corrects_the_quality()
    {
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(new MediaManagementSettings
            {
                MinimumVideoFileSizeMb = 0,
                EpisodeFileFormat = "{Series Title} - S{Season}E{Episode} [{Quality} {MediaInfo VideoCodec} {MediaInfo VideoDynamicRange}][{MediaInfo AudioLanguages}]",
            }, TestContext.Current.CancellationToken);
        }

        // Named 2160p, but the video is 1920x800.
        CopyFixture("Test.Show.S01E01.2160p.WEB-DL.x265-KRK.mkv");
        await AddDownloadAsync("Test.Show.S01E01.2160p.WEB-DL.x265-KRK", Qualities.WebDl2160.Id);

        await RunImportAsync();

        using var check = _services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var file = await db.EpisodeFiles.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(Qualities.WebDl1080.Id, file.QualityId);
        Assert.Equal(Path.Combine("Season 01", "Test Show - S01E01 [WEBDL-1080p HEVC HDR10][ES+EN].mkv"), file.RelativePath);
        Assert.Equal("fr+forced", file.EmbeddedSubtitles);
        var info = Krakarr.Media.Files.MediaInfoSummary.Parse(file.MediaInfo)!;
        Assert.Equal((1920, 800, 2), (info.Width, info.Height, info.DurationSeconds));
        var history = await db.History.OrderBy(h => h.Id).LastAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Named 2160p but the video is 1920x800", history.Message);
    }

    [Fact]
    public async Task Refuses_files_far_shorter_than_the_episode()
    {
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            await db.Episodes.Where(e => e.EpisodeNumber == 1).ExecuteUpdateAsync(x => x.SetProperty(e => e.Runtime, 45), TestContext.Current.CancellationToken);
            await scope.ServiceProvider.GetRequiredService<ISettingsService>()
                .SaveAsync(new MediaManagementSettings { MinimumVideoFileSizeMb = 0 }, TestContext.Current.CancellationToken);
        }

        CopyFixture("Test.Show.S01E01.1080p.WEB-DL.x265-KRK.mkv");
        await AddDownloadAsync("Test.Show.S01E01.1080p.WEB-DL.x265-KRK", Qualities.WebDl1080.Id);

        await RunImportAsync();

        using var check = _services.CreateScope();
        var download = await check.ServiceProvider.GetRequiredService<KrakarrDbContext>().Downloads.SingleAsync(TestContext.Current.CancellationToken);
        Assert.False(download.Imported);
        Assert.Contains("the runtime is 45 min (sample or fake?)", download.ImportMessage);
    }

    [Fact]
    public async Task Failed_import_blocklists_the_release_removes_it_and_searches_again()
    {
        WriteFile("Test.Show.S01.1080p.WEB-DL.x264-KRK/Test.Show.S01.1080p.WEB-DL.x264-KRK.exe", 4096);
        var download = await AddDownloadAsync("Test.Show.S01.1080p.WEB-DL.x264-KRK", Qualities.WebDl1080.Id);
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            await db.Downloads.Where(d => d.Id == download.Id).ExecuteUpdateAsync(x => x.SetProperty(d => d.IndexerName, "Tracker"), TestContext.Current.CancellationToken);
        }

        await RunImportAsync();

        using (var check = _services.CreateScope())
        {
            var db = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var failed = await db.Downloads.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Contains("executables instead of video", failed.ImportMessage);
            var entry = await db.Blocklist.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal((download.InfoHash, "Tracker", 1, Qualities.WebDl1080.Id), (entry.InfoHash, entry.Indexer, entry.SeriesId, entry.QualityId));
            Assert.Equal([1, 2, 3], entry.EpisodeIds);
            Assert.Contains("executables", entry.Reason);

            // The blocklist now rejects the same release, by hash or by title and indexer.
            var series = await check.ServiceProvider.GetRequiredService<SeriesService>().LoadAsync(1, TestContext.Current.CancellationToken);
            var blocklist = await FailedDownloads.ForSeriesAsync(db, 1, TestContext.Current.CancellationToken);
            var release = new ReleaseInfo { Title = "Test.Show.S01.1080p.WEB-DL.x264-KRK", Guid = "x", IndexerName = "Tracker", Size = 3L << 30, Seeders = 5 };
            var decision = EpisodeDecisionEngine.Evaluate(series!, series!.QualityProfile!, release, null, false,
                new DateOnly(2026, 1, 1), new(Blocklist: blocklist));
            Assert.Contains("Release is blocklisted", decision.Rejections);
        }

        Assert.Equal([(download.InfoHash, true)], _engine.Removed);
        var (name, work) = Assert.Single(_commands.Queued);
        Assert.Contains("Test.Show.S01.1080p.WEB-DL.x264-KRK", name);
        using (var run = _services.CreateScope())
        {
            Assert.Equal("searched", await work(run.ServiceProvider, TestContext.Current.CancellationToken));
        }

        var target = Assert.Single(_search.Targets);
        Assert.Equal((null, 1), (target.MovieId, target.SeriesId));
        Assert.Equal([1, 2, 3], target.EpisodeIds);
    }

    [Fact]
    public async Task Failed_import_keeps_the_torrent_when_redownload_is_off()
    {
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>()
                .SaveAsync(new AutomationSettings { RedownloadFailed = false }, TestContext.Current.CancellationToken);
        }

        WriteFile("Test.Show.S01.1080p.WEB-DL.x264-KRK/readme.txt", 10);
        await AddDownloadAsync("Test.Show.S01.1080p.WEB-DL.x264-KRK", Qualities.WebDl1080.Id);

        await RunImportAsync();

        using var check = _services.CreateScope();
        Assert.Equal(1, await check.ServiceProvider.GetRequiredService<KrakarrDbContext>().Blocklist.CountAsync(TestContext.Current.CancellationToken));
        Assert.Empty(_engine.Removed);
        Assert.Empty(_commands.Queued);
    }

    [Fact]
    public async Task Unmappable_files_are_not_blocklisted()
    {
        WriteFile("Random.Video.Name.mkv");
        await AddDownloadAsync("Test.Show.S01.1080p.WEB-DL.x264-KRK", Qualities.WebDl1080.Id);
        await RunImportAsync();

        using var check = _services.CreateScope();
        Assert.Equal(0, await check.ServiceProvider.GetRequiredService<KrakarrDbContext>().Blocklist.CountAsync(TestContext.Current.CancellationToken));
        Assert.Empty(_commands.Queued);
    }
}

internal sealed class NoHttp : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => throw new NotSupportedException();
}
