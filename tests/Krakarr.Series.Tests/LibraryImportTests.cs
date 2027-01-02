using Krakarr.Core.Plugins;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Krakarr.Media.Parsing;
using Krakarr.Series.LibraryImport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Series.Tests;

public class SeriesMatcherTests
{
    private static SeriesLookup L(int id, string title, int year) => new() { TmdbId = id, Title = title, Year = year };

    [Fact]
    public void Matches_title_with_country_suffix_and_year()
    {
        var m = SeriesMatcher.Pick(FolderNameParser.Parse("The Office (US)"), [L(1, "The Office", 2001), L(73244, "The Office (US)", 2005)]);
        Assert.Equal(73244, m.Series!.TmdbId);
        Assert.Equal(MatchConfidence.High, m.Confidence); // unique title match
        var withYear = SeriesMatcher.Pick(FolderNameParser.Parse("Doctor Who (2005)"), [L(76107, "Doctor Who", 1963), L(78804, "Doctor Who (2005)", 2005)]);
        Assert.Equal(78804, withYear.Series!.TmdbId);
        Assert.Equal(MatchConfidence.High, withYear.Confidence);
    }

    [Fact]
    public void Tmdb_id_in_folder_wins()
    {
        var m = SeriesMatcher.Pick(FolderNameParser.Parse("Anything {tmdb-1396}"), [L(1, "Anything", 2000)]);
        Assert.Equal(1396, m.Series!.TmdbId);
        Assert.Equal(MatchConfidence.Exact, m.Confidence);
    }

    [Fact]
    public void Low_when_no_title_matches()
    {
        Assert.Equal(MatchConfidence.Low, SeriesMatcher.Pick(FolderNameParser.Parse("Random"), [L(1, "Other", 2000)]).Confidence);
        Assert.Equal(MatchConfidence.None, SeriesMatcher.Pick(FolderNameParser.Parse("Random"), []).Confidence);
    }

    [Theory]
    [InlineData("Season 01/Show.S01E02.1080p.mkv", 1, new[] { 2 })]
    [InlineData("Show.S02E03E04.mkv", 2, new[] { 3, 4 })]
    [InlineData("Season 3/Episode 07.mkv", 3, new[] { 7 })]
    [InlineData("S04/05 - The Title.mkv", 4, new[] { 5 })]
    [InlineData("Specials/E01 Behind the scenes.mkv", 0, new[] { 1 })]
    [InlineData("Season 1/1x09.mkv", 1, new[] { 9 })]
    public void Identifies_episodes(string relative, int season, int[] episodes)
    {
        var id = SeriesLibraryImport.Identify("/tv/Show", Path.Combine("/tv/Show", relative));
        Assert.NotNull(id);
        Assert.Equal(season, id.Value.Season);
        Assert.Equal(episodes, id.Value.Episodes);
    }

    [Fact]
    public void Absolute_names_map_to_episodes_only_in_absolute_series()
    {
        var series = new Core.Domain.Series { Title = "Show", Path = "/anime/Show", QualityProfileId = 1 };
        var absolute = 0;
        foreach (var (season, count) in new[] { (0, 1), (1, 12), (2, 12) })
        {
            for (var n = 1; n <= count; n++)
            {
                series.Episodes.Add(new Episode { SeasonNumber = season, EpisodeNumber = n, AbsoluteNumber = season > 0 ? ++absolute : 1 });
            }
        }

        string F(string relative) => Path.Combine(series.Path, relative);

        // Standard numbering: an absolute name is not an episode number.
        Assert.Null(SeriesLibraryImport.MatchEpisodes(series, F("[SubsPlease] Show - 13 (1080p) [ABCD1234].mkv")).Episodes);

        series.Numbering = EpisodeNumbering.Absolute;
        var e13 = Assert.Single(SeriesLibraryImport.MatchEpisodes(series, F("[SubsPlease] Show - 13 (1080p) [ABCD1234].mkv")).Episodes!);
        Assert.Equal((2, 1), (e13.SeasonNumber, e13.EpisodeNumber));
        var range = SeriesLibraryImport.MatchEpisodes(series, F("Season 1/Show - 11-14 [1080p].mkv")).Episodes!;
        Assert.Equal([(1, 11), (1, 12), (2, 1), (2, 2)], range.Select(e => (e.SeasonNumber, e.EpisodeNumber)));
        // Season/episode names still win.
        var s01e05 = Assert.Single(SeriesLibraryImport.MatchEpisodes(series, F("Show.S01E05.1080p.mkv")).Episodes!);
        Assert.Equal((1, 5), (s01e05.SeasonNumber, s01e05.EpisodeNumber));
        Assert.Equal("absolute episode 99 unknown", SeriesLibraryImport.MatchEpisodes(series, F("Show - 99.mkv")).Problem);
    }

    [Theory]
    [InlineData("Season 02/Show - 014 - Episode 3 [WEBDL-1080p].mkv", new[] { 14 })]
    [InlineData("Season 02/Show - 014-015 - One + Two [WEBDL-1080p].mkv", new[] { 14, 15 })]
    [InlineData("Season 02/Show - 014 - 24 Hours [WEBDL-1080p].mkv", new[] { 14 })]
    [InlineData("Season 02/Show - 014 - Back to 2012 [WEBDL-1080p].mkv", new[] { 14 })]
    [InlineData("Season 02/Show - S02E03 - Three.mkv", new[] { 15 })]
    public void Continuous_series_recognize_their_own_file_names(string relative, int[] absolute)
    {
        var series = new Core.Domain.Series { Title = "Show", Path = "/tv/Show", Numbering = EpisodeNumbering.Standard, ContinuousNumbering = true };
        for (var n = 1; n <= 24; n++)
            series.Episodes.Add(new Episode { SeasonNumber = n <= 12 ? 1 : 2, EpisodeNumber = n <= 12 ? n : n - 12, AbsoluteNumber = n });

        var episodes = SeriesLibraryImport.MatchEpisodes(series, Path.Combine(series.Path, relative)).Episodes!;
        Assert.Equal(absolute, episodes.Select(e => e.AbsoluteNumber!.Value));
    }

    [Theory]
    [InlineData("random.mkv")]
    [InlineData("Extras/Making of.mkv")]
    public void Ignores_files_without_episode_numbers(string relative) =>
        Assert.Null(SeriesLibraryImport.Identify("/tv/Show", Path.Combine("/tv/Show", relative)));
}

public sealed class SeriesLibraryImportTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-tvimport");
    private ServiceProvider _services = null!;

    private sealed class FakeTmdb : ITmdbTvClient
    {
        public Task<SeriesLookup?> FindByTvdbAsync(int tvdbId, CancellationToken ct = default) =>
            Task.FromResult(tvdbId == 424242 ? new SeriesLookup { TmdbId = 9001, Title = "Test Show", Year = 2021 } : null);

        public Task<int?> GetTvdbIdAsync(int tmdbId, CancellationToken ct = default) => Task.FromResult<int?>(tmdbId == 9001 ? 424242 : null);

        public Task<IReadOnlyList<SeriesLookup>> SearchAsync(string query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SeriesLookup>>(query.Contains("test show", StringComparison.OrdinalIgnoreCase)
                ? [new SeriesLookup { TmdbId = 9001, Title = "Test Show", Year = 2021 }] : []);

        public Task<SeriesInfo> GetSeriesAsync(int tmdbId, CancellationToken ct = default) => Task.FromResult(new SeriesInfo
        {
            TmdbId = 9001, TvdbId = 424242, Title = "Test Show", Year = 2021,
            Episodes =
            [
                new EpisodeInfo { TmdbId = 1, SeasonNumber = 0, EpisodeNumber = 1, AirDate = new DateOnly(2021, 6, 1) },
                new EpisodeInfo { TmdbId = 2, SeasonNumber = 1, EpisodeNumber = 1, AirDate = new DateOnly(2021, 1, 1) },
                new EpisodeInfo { TmdbId = 3, SeasonNumber = 1, EpisodeNumber = 2, AirDate = new DateOnly(2021, 1, 8) },
                new EpisodeInfo { TmdbId = 4, SeasonNumber = 1, EpisodeNumber = 3, AirDate = new DateOnly(2021, 1, 15) },
                new EpisodeInfo { TmdbId = 5, SeasonNumber = 1, EpisodeNumber = 4, AirDate = new DateOnly(2021, 1, 22) },
            ],
        });
    }

    /// <summary>TheTVDB's view of the same show: different episode ids, and a renamed second episode.</summary>
    private readonly FakeSource _tvdb = new()
    {
        Shows = _ => new SeriesInfo
        {
            TvdbId = 424242, Title = "Test Show (TVDB)", Year = 2021, OriginalLanguage = "ja",
            AlternateTitles = [new AlternateTitleInfo("Tesuto Sho", "ja"), new AlternateTitleInfo("Serie de prueba", "es"), new AlternateTitleInfo("Testserie", "de")],
            Episodes =
            [
                new EpisodeInfo { TvdbId = 71, SeasonNumber = 1, EpisodeNumber = 1, AirDate = new DateOnly(2021, 1, 1) },
                new EpisodeInfo { TvdbId = 72, SeasonNumber = 1, EpisodeNumber = 2, Title = "Renamed", AirDate = new DateOnly(2021, 1, 8) },
            ],
        },
    };

    /// <summary>TheXEM: scene season 2 starts at TheTVDB's S01E02.</summary>
    private sealed class FakeXem : ISceneMappingProvider
    {
        public string Name => "thexem";
        public string DisplayName => "TheXEM";

        public Task<IReadOnlyList<Series.SceneMapping>> GetMappingsAsync(PluginValues settings, int tvdbId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Series.SceneMapping>>(tvdbId == 424242 ? [new Series.SceneMapping(1, 1, 1, 1), new Series.SceneMapping(1, 2, 2, 1)] : []);

        public Task<IReadOnlyList<string>> GetNamesAsync(PluginValues settings, int tvdbId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(tvdbId == 424242 ? ["Test Show", "Test Show Scene"] : []);
    }

    private readonly FakeSceneMappingDirectory _sceneMappings = new(new FakeXem());

    private sealed class Unused : IIndexerSearchService, IDownloadService
    {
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
        services.AddSingleton<ITmdbTvClient, FakeTmdb>();
        services.AddSingleton<SeriesSourceDirectory>(new FakeSourceDirectory(_tvdb));
        services.AddSingleton<SceneMappingDirectory>(_sceneMappings);
        services.AddScoped<ISeriesMetadata, SeriesMetadata>();
        services.AddSingleton<IIndexerSearchService, Unused>();
        services.AddSingleton<IDownloadService, Unused>();
        services.AddSingleton<IEventHub, NullEventHub>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<SeriesService>();
        services.AddSingleton<Krakarr.Core.MediaServers.IMediaServerNotifier, RecordingNotifier>();
        services.AddScoped<SeriesOrganizer>();
        services.AddScoped<SeriesLibraryImport>();
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.QualityProfiles.Add(new QualityProfile { Name = "HD", AllowedQualityIds = [16], CutoffQualityId = 16 });
        // Series folders must be direct children of a configured root folder.
        db.RootFolders.Add(new RootFolder { Path = _root.FullName, MediaType = MediaType.Series });
        db.RootFolders.Add(new RootFolder { Path = "/tv", MediaType = MediaType.Series });
        await db.SaveChangesAsync();

        var show = Path.Combine(_root.FullName, "Test Show (2021)");
        Write(show, "Season 01/Test.Show.S01E01E02.1080p.WEB-DL.x264-GRP.mkv", 4000);
        Write(show, "Season 01/Test.Show.S01E02.720p.HDTV.x264-OLD.mkv", 1000);  // duplicate, worse quality
        Write(show, "Season 01/Test.Show.S01E03.1080p.WEB-DL.x264-GRP.mkv", 2000);
        Write(show, "Season 01/Test.Show.S01E09.1080p.WEB-DL.x264-GRP.mkv", 2000); // unknown episode
        Write(show, "Specials/E01 Behind the Scenes.mkv", 1500);
        Write(show, "Extras/Bloopers.mkv", 900);
        Write(show, "Season 01/Test.Show.S01E01.en.srt", 10);
    }

    private static void Write(string dir, string relative, int bytes)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        _root.Delete(true);
    }

    [Fact]
    public async Task Scans_and_imports_existing_episode_files()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var import = scope.ServiceProvider.GetRequiredService<SeriesLibraryImport>();
        var root = await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().RootFolders.FirstAsync(r => r.Path == _root.FullName, ct);

        var scan = await import.ScanAsync(root, ct);
        var row = Assert.Single(scan);
        Assert.Equal(9001, row.Match!.TmdbId);
        Assert.Equal(MatchConfidence.High, row.Confidence);
        Assert.Equal(6, row.VideoFileCount);
        Assert.Equal(5, row.EpisodeFileCount); // Bloopers has no episode number

        var (_, summary) = await import.ImportAsync(new SeriesImportItem(row.Path, 9001, null, 1), ct);
        Assert.StartsWith("Test Show: 4 episode(s) linked", summary);
        Assert.Contains("S01E02.720p", summary.Replace("Test.Show.", ""));
        Assert.Contains("(duplicate)", summary);
        Assert.Contains("S01E09 unknown", summary);
        Assert.Contains("Bloopers.mkv (no episode number)", summary);

        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var series = await db.Series.SingleAsync(ct);
        Assert.Equal(row.Path, series.Path);
        Assert.True(series.SeasonFolder);
        var episodes = await db.Episodes.Include(e => e.EpisodeFile).OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).ToListAsync(ct);
        Assert.Equal(Path.Combine("Specials", "E01 Behind the Scenes.mkv"), episodes[0].EpisodeFile!.RelativePath);
        Assert.Equal(episodes[1].EpisodeFileId, episodes[2].EpisodeFileId); // multi-episode file shared by E01+E02
        Assert.Equal(Qualities.WebDl1080.Id, episodes[2].EpisodeFile!.QualityId);
        Assert.NotNull(episodes[3].EpisodeFile);
        Assert.Null(episodes[4].EpisodeFile); // S01E04 missing
        Assert.Equal(3, await db.EpisodeFiles.CountAsync(ct));
        Assert.True(File.Exists(Path.Combine(series.Path, episodes[1].EpisodeFile!.RelativePath))); // untouched

        Assert.Empty(await import.ScanAsync(root, ct)); // already imported
    }

    [Fact]
    public async Task Renames_the_folder_and_files_after_import_when_asked()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.Move(Path.Combine(_root.FullName, "Test Show (2021)"), Path.Combine(_root.FullName, "testshow"));
        using var scope = _services.CreateScope();

        var (id, summary) = await scope.ServiceProvider.GetRequiredService<SeriesLibraryImport>().ImportAsync(
            new SeriesImportItem(Path.Combine(_root.FullName, "testshow"), 9001, null, 1, Rename: true), ct);

        Assert.Contains("4 episode(s) linked", summary);
        Assert.Contains("renamed 3 files", summary);
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var series = await db.Series.AsNoTracking().SingleAsync(ct);
        Assert.Equal((id, Path.Combine(_root.FullName, "Test Show (2021)")), (series.Id, series.Path));
        var files = await db.EpisodeFiles.AsNoTracking().Select(f => f.RelativePath).ToListAsync(ct);
        Assert.Contains(files, f => f.StartsWith(Path.Combine("Season 01", "Test Show - S01E01-E02"), StringComparison.Ordinal));
        Assert.All(files, f => Assert.True(File.Exists(Path.Combine(series.Path, f)), f));
        Assert.True(File.Exists(Path.Combine(series.Path, "Extras", "Bloopers.mkv"))); // unknown files only move with the folder
        Assert.Equal(4, await db.History.CountAsync(h => h.SeriesId == id && h.EventType == HistoryEventType.Renamed, ct));
    }

    [Fact]
    public async Task Tvdb_tag_in_folder_is_resolved_through_tmdb()
    {
        using var scope = _services.CreateScope();
        var import = scope.ServiceProvider.GetRequiredService<SeriesLibraryImport>();
        var ct = TestContext.Current.CancellationToken;
        var m = await import.MatchAsync(FolderNameParser.Parse("Something Else {tvdb-424242}"), ct);
        Assert.Equal(424242, m.Series!.TvdbId);
        Assert.Equal(MatchConfidence.Exact, m.Confidence);

        // Adding by the TVDB id alone resolves the TMDB show while TMDB is the source.
        var added = await scope.ServiceProvider.GetRequiredService<SeriesService>().AddAsync(new AddSeriesRequest(null, 424242, 1, "/tv"), ct);
        Assert.Equal(9001, added.TmdbId);
        Assert.Equal(424242, added.TvdbId);
        Assert.Equal("Test Show", added.Title);
    }

    [Fact]
    public async Task Switching_the_source_to_tvdb_refreshes_from_tvdb_and_keeps_episodes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SeriesService>();
        var added = await service.AddAsync(new AddSeriesRequest(9001, null, 1, "/tv"), ct);
        var s01e02 = added.Episodes.Single(e => e is { SeasonNumber: 1, EpisodeNumber: 2 }).Id;

        await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(Values.FromTvdb(), ct);
        await service.RefreshAsync((await service.LoadAsync(added.Id, ct))!, ct);

        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var series = await db.Series.AsNoTracking().Include(x => x.Episodes).SingleAsync(ct);
        Assert.Equal("Test Show (TVDB)", series.Title);
        Assert.Equal(9001, series.TmdbId); // kept
        Assert.Equal(2, series.Episodes.Count); // TVDB's list wins
        var e2 = series.Episodes.Single(e => e.EpisodeNumber == 2);
        Assert.Equal(s01e02, e2.Id);
        Assert.Equal("Renamed", e2.Title);
        Assert.Equal(72, e2.TvdbId);
        Assert.Equal(3, e2.TmdbId); // TMDB id kept for switching back
    }

    [Fact]
    public async Task Refresh_keeps_the_episodes_when_the_source_is_not_loaded_or_knows_none()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SeriesService>();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var added = await service.AddAsync(new AddSeriesRequest(9001, null, 1, "/tv"), ct);
        var before = await db.Episodes.CountAsync(ct);
        await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(Values.FromTvdb(), ct);

        _tvdb.Shows = id => new SeriesInfo { TvdbId = id, Title = "Test Show" };
        await service.RefreshAsync((await service.LoadAsync(added.Id, ct))!, ct);
        Assert.Equal(before, await db.Episodes.CountAsync(ct));

        ((FakeSourceDirectory)scope.ServiceProvider.GetRequiredService<SeriesSourceDirectory>()).Loaded.Clear();
        var error = await Assert.ThrowsAsync<Krakarr.Core.Metadata.MetadataException>(async () => await service.RefreshAsync((await service.LoadAsync(added.Id, ct))!, ct));
        Assert.Contains("isn't loaded", error.Message);
        Assert.Equal(before, await db.Episodes.CountAsync(ct));
    }

    [Fact]
    public async Task Refresh_stores_alternate_titles_and_scene_mapping_and_keeps_user_titles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SeriesService>();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        await settings.SaveAsync(new LanguageSettings { Preferred = ["es"] }, ct);
        var added = await service.AddAsync(new AddSeriesRequest(9001, null, 1, "/tv"), ct);
        added.AlternateTitles.Add(new AlternateTitle { Title = "Mine", NormalizedTitle = "mine", Source = AlternateTitleSource.User });
        await db.SaveChangesAsync(ct);

        await settings.SaveAsync(Values.FromTvdb() with { SceneMappingProvider = "thexem" }, ct);
        db.ChangeTracker.Clear();
        await service.RefreshAsync((await service.LoadAsync(added.Id, ct))!, ct);

        var titles = await db.AlternateTitles.AsNoTracking().Where(t => t.SeriesId == added.Id).ToListAsync(ct);
        // Original language and wanted language kept, German dropped. The title is now TheTVDB's, so XEM's "Test Show" is an alternate.
        Assert.Equal(
            [("Mine", AlternateTitleSource.User), ("Serie de prueba", AlternateTitleSource.Metadata), ("Test Show", AlternateTitleSource.Scene),
             ("Test Show Scene", AlternateTitleSource.Scene), ("Tesuto Sho", AlternateTitleSource.Metadata)],
            titles.Select(t => (t.Title, t.Source)).OrderBy(t => t.Title, StringComparer.Ordinal));
        Assert.Equal("testshowscene", titles.Single(t => t.Title == "Test Show Scene").NormalizedTitle);

        var episodes = await db.Episodes.AsNoTracking().Where(e => e.SeriesId == added.Id).OrderBy(e => e.EpisodeNumber).ToListAsync(ct);
        Assert.Equal([(1, 1), (2, 1)], episodes.Select(e => (e.SceneSeasonNumber!.Value, e.SceneEpisodeNumber!.Value)));

        // Without its plugin the mapping stays as it is.
        var provider = _sceneMappings.Loaded[0];
        _sceneMappings.Loaded.Clear();
        db.ChangeTracker.Clear();
        await service.RefreshAsync((await service.LoadAsync(added.Id, ct))!, ct);
        Assert.Equal(2, await db.Episodes.CountAsync(e => e.SeriesId == added.Id && e.SceneSeasonNumber != null, ct));
        Assert.Equal(2, await db.AlternateTitles.CountAsync(t => t.SeriesId == added.Id && t.Source == AlternateTitleSource.Scene, ct));
        _sceneMappings.Loaded.Add(provider);

        // Turning scene mapping off forgets XEM's data and keeps the rest.
        await settings.SaveAsync(Values.FromTvdb(), ct);
        db.ChangeTracker.Clear();
        await service.RefreshAsync((await service.LoadAsync(added.Id, ct))!, ct);
        Assert.Equal(["Mine", "Serie de prueba", "Tesuto Sho"],
            (await db.AlternateTitles.AsNoTracking().Where(t => t.SeriesId == added.Id).Select(t => t.Title).ToListAsync(ct)).Order(StringComparer.Ordinal));
        Assert.All(await db.Episodes.AsNoTracking().Where(e => e.SeriesId == added.Id).ToListAsync(ct), e => Assert.Null(e.SceneSeasonNumber));
    }

    [Fact]
    public async Task Refresh_resolves_series_added_with_tvdb_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<SeriesService>();

        // As left by the migrations: TVDB id kept, TMDB id unknown, episode ids cleared.
        var legacy = new Core.Domain.Series { TvdbId = 424242, Title = "Test Show", Path = "/tv/Test Show", QualityProfileId = 1 };
        legacy.Seasons.Add(new Season { SeasonNumber = 1 });
        legacy.Episodes.Add(new Episode { SeasonNumber = 1, EpisodeNumber = 1, Monitored = true });
        db.Series.Add(legacy);
        await db.SaveChangesAsync(ct);
        var keptEpisodeId = legacy.Episodes[0].Id;

        await service.RefreshAsync((await service.LoadAsync(legacy.Id, ct))!, ct);

        var series = await db.Series.AsNoTracking().Include(x => x.Episodes).SingleAsync(ct);
        Assert.Equal(9001, series.TmdbId);
        Assert.Equal(424242, series.TvdbId);
        Assert.Equal(5, series.Episodes.Count);
        var s01e01 = series.Episodes.Single(e => e.SeasonNumber == 1 && e.EpisodeNumber == 1);
        Assert.Equal(keptEpisodeId, s01e01.Id); // matched by season/number, not recreated
        Assert.Equal(2, s01e01.TmdbId);
    }

    [Fact]
    public async Task Refresh_keeps_an_edited_title_and_follows_metadata_otherwise()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SeriesService>();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var added = await service.AddAsync(new AddSeriesRequest(9001, null, 1, "/tv"), ct);
        Assert.Equal("Test Show", added.MetadataTitle);
        Assert.False(SeriesService.HasCustomTitle(added));

        SeriesService.SetTitle(added, "  The Test Show (US)  ");
        await db.SaveChangesAsync(ct);
        Assert.Equal("The Test Show (US)", added.Title);
        Assert.Equal("test show (us)", added.SortTitle);

        db.ChangeTracker.Clear();
        await service.RefreshAsync((await service.LoadAsync(added.Id, ct))!, ct);
        var series = await db.Series.AsNoTracking().SingleAsync(ct);
        Assert.Equal("The Test Show (US)", series.Title); // the edit survives the refresh
        Assert.Equal("Test Show", series.MetadataTitle);

        // A blank title goes back to the metadata title, which refreshes then follow again.
        db.ChangeTracker.Clear();
        var loaded = (await service.LoadAsync(added.Id, ct))!;
        SeriesService.SetTitle(loaded, " ");
        await db.SaveChangesAsync(ct);
        Assert.Equal("Test Show", loaded.Title);
        Assert.False(SeriesService.HasCustomTitle(loaded));
        await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(Values.FromTvdb(), ct);
        await service.RefreshAsync(loaded, ct);
        Assert.Equal("Test Show (TVDB)", (await db.Series.AsNoTracking().SingleAsync(ct)).Title);
    }

    [Fact]
    public async Task Add_with_a_custom_title_gets_its_own_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SeriesService>();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        // A different show with the same name already took the folder the metadata title gives.
        var other = await service.AddAsync(new AddSeriesRequest(9001, null, 1, "/tv"), ct);
        var takenPath = other.Path;
        other.TmdbId = 1;
        other.TvdbId = null;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddAsync(new AddSeriesRequest(9001, null, 1, "/tv"), ct));
        Assert.StartsWith("Another series already uses", conflict.Message);

        var added = await service.AddAsync(new AddSeriesRequest(9001, null, 1, "/tv", Title: "Test Show (US)"), ct);
        Assert.Equal("Test Show (US)", added.Title);
        Assert.Equal("Test Show", added.MetadataTitle);
        Assert.NotEqual(takenPath, added.Path);
        Assert.Contains("Test Show (US)", added.Path);
    }

    [Fact]
    public async Task Rescan_links_absolute_numbered_files_once_the_series_uses_absolute_numbering()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var import = scope.ServiceProvider.GetRequiredService<SeriesLibraryImport>();
        var service = scope.ServiceProvider.GetRequiredService<SeriesService>();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var showDir = Path.Combine(_root.FullName, "Anime Show");
        Write(showDir, "[Group] Anime Show - 02 [1080p].mkv", 2000);
        Write(showDir, "[Group] Anime Show - 03 [1080p].mkv", 2000);

        var (_, summary) = await import.ImportAsync(new SeriesImportItem(showDir, 9001, null, 1), ct);
        Assert.StartsWith("Test Show: 0 episode(s) linked", summary); // standard numbering

        var series = (await service.LoadAsync((await db.Series.SingleAsync(ct)).Id, ct))!;
        series.Numbering = EpisodeNumbering.Absolute;
        foreach (var e in series.Episodes.Where(e => e.SeasonNumber > 0)) e.AbsoluteNumber = e.EpisodeNumber;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        await service.RescanDiskAsync((await service.LoadAsync(series.Id, ct))!, ct);
        var linked = await db.Episodes.AsNoTracking().Where(e => e.SeriesId == series.Id && e.EpisodeFileId != null)
            .OrderBy(e => e.EpisodeNumber).Select(e => e.EpisodeNumber).ToListAsync(ct);
        Assert.Equal([2, 3], linked);
        Assert.All(await db.EpisodeFiles.AsNoTracking().ToListAsync(ct), f => Assert.Equal(1, f.SeasonNumber));
    }

    [Fact]
    public async Task Refresh_rescans_disk_for_added_modified_and_deleted_episode_files()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = _services.CreateScope();
        var import = scope.ServiceProvider.GetRequiredService<SeriesLibraryImport>();
        var service = scope.ServiceProvider.GetRequiredService<SeriesService>();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var showDir = Path.Combine(_root.FullName, "Test Show (2021)");

        Write(showDir, "Season 01/Test.Show.S01E01E02.1080p.WEB-DL.x264-GRP.en.srt", 10);
        await import.ImportAsync(new SeriesImportItem(showDir, 9001, null, 1), ct);
        var seriesId = (await db.Series.SingleAsync(ct)).Id;

        // S01E01 already picked up the .en.srt sidecar on import.
        var initialE1FileId = (await db.Episodes.SingleAsync(e => e.SeasonNumber == 1 && e.EpisodeNumber == 1, ct)).EpisodeFileId!.Value;
        Assert.Single(await db.SubtitleFiles.Where(s => s.EpisodeFileId == initialE1FileId).ToListAsync(ct), s => s.Language == "en" && s.Provider == "disk");

        // 1. Add a file for missing S01E04 + sidecar subtitle, delete S01E03's file from disk, and modify S01E01E02 in place.
        Write(showDir, "Season 01/Test.Show.S01E04.1080p.BluRay.x264-SPARKS.mkv", 3200);
        Write(showDir, "Season 01/Test.Show.S01E04.1080p.BluRay.x264-SPARKS.es.srt", 40);
        File.Delete(Path.Combine(showDir, "Season 01/Test.Show.S01E03.1080p.WEB-DL.x264-GRP.mkv"));
        // Also remove the duplicate S01E02 720p file so only the modified S01E01E02 remains for E01/E02.
        File.Delete(Path.Combine(showDir, "Season 01/Test.Show.S01E02.720p.HDTV.x264-OLD.mkv"));
        Write(showDir, "Season 01/Test.Show.S01E01E02.1080p.WEB-DL.x264-GRP.mkv", 4500);
        File.Delete(Path.Combine(showDir, "Season 01/Test.Show.S01E01E02.1080p.WEB-DL.x264-GRP.en.srt"));

        db.ChangeTracker.Clear();
        await service.RefreshAsync((await service.LoadAsync(seriesId, ct))!, ct);

        db.ChangeTracker.Clear();
        var episodes = await db.Episodes.Include(e => e.EpisodeFile)
            .Where(e => e.SeriesId == seriesId && e.SeasonNumber == 1)
            .OrderBy(e => e.EpisodeNumber)
            .ToListAsync(ct);

        // S01E01+E02 kept and updated size to 4500; deleted .en.srt removed from SubtitleFiles.
        Assert.Equal(4500, episodes[0].EpisodeFile!.Size);
        Assert.Equal(episodes[0].EpisodeFileId, episodes[1].EpisodeFileId);
        Assert.Empty(await db.SubtitleFiles.Where(s => s.EpisodeFileId == episodes[0].EpisodeFileId).ToListAsync(ct));

        // S01E03 unlinked and its EpisodeFile removed; FileDeleted recorded in history.
        Assert.Null(episodes[2].EpisodeFileId);
        Assert.Null(episodes[2].EpisodeFile);
        var history = await db.History.Where(h => h.SeriesId == seriesId).ToListAsync(ct);
        Assert.Contains(history, h => h.EventType == HistoryEventType.FileDeleted && h.SourceTitle.Contains("S01E03"));

        // S01E04 linked to the new BluRay-1080p file, Imported history recorded, and .es.srt synced.
        Assert.NotNull(episodes[3].EpisodeFile);
        Assert.Equal(Qualities.Bluray1080.Id, episodes[3].EpisodeFile!.QualityId);
        Assert.Equal("SPARKS", episodes[3].EpisodeFile!.ReleaseGroup);
        Assert.Equal(3200, episodes[3].EpisodeFile!.Size);
        Assert.Contains(history, h => h.EventType == HistoryEventType.Imported && h.Message != null && h.Message.Contains("S01E04"));
        Assert.Single(await db.SubtitleFiles.Where(s => s.EpisodeFileId == episodes[3].EpisodeFileId).ToListAsync(ct), s => s.Language == "es");
    }
}
