using Krakarr.Core.Metadata;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Krakarr.Media.Parsing;
using Krakarr.Movies.LibraryImport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Movies.Tests;

public class MovieMatcherTests
{
    private static MovieLookup L(int id, string title, int year, string? original = null) => new() { TmdbId = id, Title = title, Year = year, OriginalTitle = original };

    [Fact]
    public void High_when_title_and_year_match()
    {
        var m = MovieMatcher.Pick(FolderNameParser.Parse("The Matrix (1999)"), [L(1, "The Matrix Reloaded", 2003), L(603, "The Matrix", 1999)]);
        Assert.Equal(603, m.Movie!.TmdbId);
        Assert.Equal(MatchConfidence.High, m.Confidence);
    }

    [Fact]
    public void Matches_original_title()
    {
        var m = MovieMatcher.Pick(FolderNameParser.Parse("Le fabuleux destin d'Amélie Poulain (2001)"),
            [L(194, "Amélie", 2001, "Le fabuleux destin d'Amélie Poulain")]);
        Assert.Equal(MatchConfidence.High, m.Confidence);
    }

    [Fact]
    public void Medium_when_year_missing_or_off_by_one()
    {
        Assert.Equal(MatchConfidence.Medium, MovieMatcher.Pick(FolderNameParser.Parse("The Matrix"), [L(603, "The Matrix", 1999)]).Confidence);
        Assert.Equal(MatchConfidence.Medium, MovieMatcher.Pick(FolderNameParser.Parse("The Matrix (2000)"), [L(603, "The Matrix", 1999)]).Confidence);
    }

    [Fact]
    public void Low_or_none_otherwise()
    {
        var low = MovieMatcher.Pick(FolderNameParser.Parse("Some Home Video"), [L(5, "Home Alone", 1990)]);
        Assert.Equal(MatchConfidence.Low, low.Confidence);
        Assert.Equal(MatchConfidence.None, MovieMatcher.Pick(FolderNameParser.Parse("Nothing"), []).Confidence);
    }
}

public sealed class MovieLibraryImportTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-libimport");
    private ServiceProvider _services = null!;

    private sealed class FakeTmdb : ITmdbClient
    {
        private static readonly MovieLookup Matrix = new() { TmdbId = 603, ImdbId = "tt0133093", Title = "The Matrix", Year = 1999 };
        public Task<IReadOnlyList<MovieLookup>> SearchAsync(string query, int? year, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MovieLookup>>(query.Contains("matrix", StringComparison.OrdinalIgnoreCase) ? [Matrix] : []);
        public Task<MovieLookup> GetMovieAsync(int tmdbId, CancellationToken ct = default) =>
            tmdbId == 603 ? Task.FromResult(Matrix) : throw new MetadataException("not found");
        public Task<MovieLookup?> FindByImdbAsync(string imdbId, CancellationToken ct = default) =>
            Task.FromResult<MovieLookup?>(imdbId == "tt0133093" ? Matrix : null);
    }

    private sealed class NullNotifier : Krakarr.Core.MediaServers.IMediaServerNotifier
    {
        public void PathChanged(string path) { /* no media servers here */ }
    }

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
        services.AddSingleton<ITmdbClient, FakeTmdb>();
        services.AddSingleton<IIndexerSearchService, Unused>();
        services.AddSingleton<IDownloadService, Unused>();
        services.AddSingleton<IEventHub, NullEventHub>();
        services.AddScoped<MovieService>();
        services.AddSingleton<Krakarr.Core.MediaServers.IMediaServerNotifier, NullNotifier>();
        services.AddScoped<MovieOrganizer>();
        services.AddScoped<MovieLibraryImport>();
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.QualityProfiles.Add(new QualityProfile { Name = "HD", AllowedQualityIds = [17], CutoffQualityId = 17 });
        db.RootFolders.Add(new RootFolder { Path = _root.FullName, MediaType = MediaType.Movie });
        await db.SaveChangesAsync();

        Write("The Matrix (1999)/The.Matrix.1999.1080p.BluRay.x264-SPARKS.mkv", 5000);
        Write("The Matrix (1999)/Sample/sample.mkv", 100);
        Write("The Matrix (1999)/movie.nfo", 10);
        Write("Holiday Clips/clip.mkv", 300);
        Directory.CreateDirectory(Path.Combine(_root.FullName, "Empty Folder"));
    }

    private void Write(string relative, int bytes)
    {
        var path = Path.Combine(_root.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        _root.Delete(true);
    }

    private async Task<T> With<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = _services.CreateScope();
        return await f(scope.ServiceProvider);
    }

    [Fact]
    public async Task Scans_matches_and_imports_in_place()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = await With(sp => sp.GetRequiredService<KrakarrDbContext>().RootFolders.SingleAsync(ct));
        var scan = await With(sp => sp.GetRequiredService<MovieLibraryImport>().ScanAsync(root, ct));

        Assert.Equal(["Empty Folder", "Holiday Clips", "The Matrix (1999)"], scan.Select(s => s.FolderName));
        var matrix = scan.Single(s => s.FolderName == "The Matrix (1999)");
        Assert.Equal(MatchConfidence.High, matrix.Confidence);
        Assert.Equal(603, matrix.Match!.TmdbId);
        Assert.Equal("Bluray-1080p", matrix.VideoFile!.Quality);
        Assert.Equal(1, matrix.VideoFileCount); // sample excluded
        Assert.Equal(MatchConfidence.None, scan.Single(s => s.FolderName == "Holiday Clips").Confidence);

        var summary = await With(sp => sp.GetRequiredService<MovieLibraryImport>().ImportAsync(new MovieImportItem(matrix.Path, 603, 1), ct));
        Assert.Equal("The Matrix: Bluray-1080p", summary);

        var movie = await With(sp => sp.GetRequiredService<KrakarrDbContext>().Movies.Include(m => m.MovieFile).SingleAsync(ct));
        Assert.Equal(matrix.Path, movie.Path); // not renamed
        Assert.Equal("The.Matrix.1999.1080p.BluRay.x264-SPARKS.mkv", movie.MovieFile!.RelativePath);
        Assert.Equal("SPARKS", movie.MovieFile.ReleaseGroup);
        Assert.True(File.Exists(Path.Combine(movie.Path, movie.MovieFile.RelativePath))); // not moved

        // Rescan: the imported folder is no longer offered.
        var rescan = await With(sp => sp.GetRequiredService<MovieLibraryImport>().ScanAsync(root, ct));
        Assert.DoesNotContain(rescan, s => s.FolderName == "The Matrix (1999)");
    }

    [Fact]
    public async Task Renames_the_folder_and_file_after_import_when_asked()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("matrix/matrix.1080p.bluray.mkv", 5000);
        Write("matrix/matrix.1080p.bluray.en.srt", 10);
        Directory.Delete(Path.Combine(_root.FullName, "The Matrix (1999)"), true);

        var summary = await With(sp => sp.GetRequiredService<MovieLibraryImport>().ImportAsync(
            new MovieImportItem(Path.Combine(_root.FullName, "matrix"), 603, 1, Rename: true), ct));

        Assert.StartsWith("The Matrix: Bluray-1080p · The Matrix: moved folder to ", summary);
        var movie = await With(sp => sp.GetRequiredService<KrakarrDbContext>().Movies.Include(m => m.MovieFile).SingleAsync(ct));
        Assert.Equal(Path.Combine(_root.FullName, "The Matrix (1999)"), movie.Path);
        Assert.Equal("The Matrix (1999) [Bluray-1080p].mkv", movie.MovieFile!.RelativePath);
        Assert.True(File.Exists(Path.Combine(movie.Path, movie.MovieFile.RelativePath)));
        var subtitle = await With(sp => sp.GetRequiredService<KrakarrDbContext>().SubtitleFiles.SingleAsync(ct));
        Assert.Equal(Path.Combine(movie.Path, "The Matrix (1999) [Bluray-1080p].en.srt"), subtitle.Path);
        Assert.True(File.Exists(subtitle.Path));
    }

    [Fact]
    public async Task Keeps_the_import_when_the_new_folder_name_is_taken()
    {
        var ct = TestContext.Current.CancellationToken;
        Write("matrix/matrix.1080p.bluray.mkv", 5000); // "The Matrix (1999)" is there as well

        var summary = await With(sp => sp.GetRequiredService<MovieLibraryImport>().ImportAsync(
            new MovieImportItem(Path.Combine(_root.FullName, "matrix"), 603, 1, Rename: true), ct));

        Assert.Contains("skipped: folder ", summary);
        var movie = await With(sp => sp.GetRequiredService<KrakarrDbContext>().Movies.SingleAsync(ct));
        Assert.Equal(Path.Combine(_root.FullName, "matrix"), movie.Path);
        Assert.True(File.Exists(Path.Combine(movie.Path, "The Matrix (1999) [Bluray-1080p].mkv")));
    }

    [Fact]
    public async Task Exact_match_from_folder_id()
    {
        var match = await With(sp => sp.GetRequiredService<MovieLibraryImport>().MatchAsync(FolderNameParser.Parse("Whatever [imdbid-tt0133093]"), TestContext.Current.CancellationToken));
        Assert.Equal(MatchConfidence.Exact, match.Confidence);
        Assert.Equal(603, match.Movie!.TmdbId);
    }

    [Fact]
    public async Task Refresh_rescans_disk_for_added_modified_and_deleted_files()
    {
        var ct = TestContext.Current.CancellationToken;
        // 1. Add movie when its folder has no video file yet, then place a video file and sidecar subtitle on disk and refresh.
        var folder = Path.Combine(_root.FullName, "The Matrix (1999)");
        var originalFile = Path.Combine(folder, "The.Matrix.1999.1080p.BluRay.x264-SPARKS.mkv");
        File.Delete(originalFile);

        var added = await With(sp => sp.GetRequiredService<MovieService>().AddAsync(new AddMovieRequest(603, 1, _root.FullName), ct));
        Assert.Null(added.MovieFile);

        Write("The Matrix (1999)/The.Matrix.1999.720p.WEB-DL.x264-GRP.mkv", 2500);
        Write("The Matrix (1999)/The.Matrix.1999.720p.WEB-DL.x264-GRP.en.srt", 50);

        await With(async sp =>
        {
            var db = sp.GetRequiredService<KrakarrDbContext>();
            var m = await db.Movies.Include(x => x.MovieFile).SingleAsync(x => x.Id == added.Id, ct);
            await sp.GetRequiredService<MovieService>().RefreshAsync(m, ct);
            return 0;
        });

        await With(async sp =>
        {
            var db = sp.GetRequiredService<KrakarrDbContext>();
            var m = await db.Movies.Include(x => x.MovieFile).SingleAsync(x => x.Id == added.Id, ct);
            Assert.NotNull(m.MovieFile);
            Assert.Equal("The.Matrix.1999.720p.WEB-DL.x264-GRP.mkv", m.MovieFile.RelativePath);
            Assert.Equal(2500, m.MovieFile.Size);
            Assert.Equal(Qualities.WebDl720.Id, m.MovieFile.QualityId);
            Assert.Equal("GRP", m.MovieFile.ReleaseGroup);
            var subs = await db.SubtitleFiles.Where(s => s.MovieFileId == m.MovieFile.Id).ToListAsync(ct);
            Assert.Single(subs, s => s.Language == "en" && s.Provider == "disk");
            Assert.Contains(await db.History.Where(h => h.MovieId == m.Id).ToListAsync(ct),
                h => h.EventType == HistoryEventType.Imported && h.SourceTitle == "The.Matrix.1999.720p.WEB-DL.x264-GRP.mkv");
            return 0;
        });

        // 2. Replace the video file on disk with a 2160p Remux and remove the old 720p file + sidecar subtitle.
        File.Delete(Path.Combine(folder, "The.Matrix.1999.720p.WEB-DL.x264-GRP.mkv"));
        File.Delete(Path.Combine(folder, "The.Matrix.1999.720p.WEB-DL.x264-GRP.en.srt"));
        Write("The Matrix (1999)/The.Matrix.1999.2160p.UHD.BluRay.REMUX.HEVC-FRAMESTOR.mkv", 9000);
        Write("The Matrix (1999)/The.Matrix.1999.2160p.UHD.BluRay.REMUX.HEVC-FRAMESTOR.fr.forced.srt", 60);

        await With(async sp =>
        {
            var db = sp.GetRequiredService<KrakarrDbContext>();
            var m = await db.Movies.Include(x => x.MovieFile).SingleAsync(x => x.Id == added.Id, ct);
            await sp.GetRequiredService<MovieService>().RefreshAsync(m, ct);
            return 0;
        });

        await With(async sp =>
        {
            var db = sp.GetRequiredService<KrakarrDbContext>();
            var m = await db.Movies.Include(x => x.MovieFile).SingleAsync(x => x.Id == added.Id, ct);
            Assert.NotNull(m.MovieFile);
            Assert.Equal("The.Matrix.1999.2160p.UHD.BluRay.REMUX.HEVC-FRAMESTOR.mkv", m.MovieFile.RelativePath);
            Assert.Equal(9000, m.MovieFile.Size);
            Assert.Equal(Qualities.Remux2160.Id, m.MovieFile.QualityId);
            Assert.Equal("FRAMESTOR", m.MovieFile.ReleaseGroup);
            var subs = await db.SubtitleFiles.Where(s => s.MovieFileId == m.MovieFile.Id).ToListAsync(ct);
            var sub = Assert.Single(subs);
            Assert.Equal("fr", sub.Language);
            Assert.True(sub.Forced);
            var history = await db.History.Where(h => h.MovieId == m.Id).ToListAsync(ct);
            Assert.Contains(history, h => h.EventType == HistoryEventType.FileDeleted && h.SourceTitle == "The.Matrix.1999.720p.WEB-DL.x264-GRP.mkv");
            Assert.Contains(history, h => h.EventType == HistoryEventType.Imported && h.SourceTitle == "The.Matrix.1999.2160p.UHD.BluRay.REMUX.HEVC-FRAMESTOR.mkv");
            return 0;
        });

        // 3. Modify the file in-place (different byte size) and delete the sidecar subtitle on disk.
        Write("The Matrix (1999)/The.Matrix.1999.2160p.UHD.BluRay.REMUX.HEVC-FRAMESTOR.mkv", 9500);
        File.Delete(Path.Combine(folder, "The.Matrix.1999.2160p.UHD.BluRay.REMUX.HEVC-FRAMESTOR.fr.forced.srt"));

        await With(async sp =>
        {
            var db = sp.GetRequiredService<KrakarrDbContext>();
            var m = await db.Movies.Include(x => x.MovieFile).SingleAsync(x => x.Id == added.Id, ct);
            await sp.GetRequiredService<MovieService>().RefreshAsync(m, ct);
            return 0;
        });

        await With(async sp =>
        {
            var db = sp.GetRequiredService<KrakarrDbContext>();
            var m = await db.Movies.Include(x => x.MovieFile).SingleAsync(x => x.Id == added.Id, ct);
            Assert.Equal(9500, m.MovieFile!.Size);
            Assert.Empty(await db.SubtitleFiles.Where(s => s.MovieFileId == m.MovieFile.Id).ToListAsync(ct));
            return 0;
        });

        // 4. Delete the video file from disk and refresh: MovieFile is removed and FileDeleted history is recorded.
        File.Delete(Path.Combine(folder, "The.Matrix.1999.2160p.UHD.BluRay.REMUX.HEVC-FRAMESTOR.mkv"));

        await With(async sp =>
        {
            var db = sp.GetRequiredService<KrakarrDbContext>();
            var m = await db.Movies.Include(x => x.MovieFile).SingleAsync(x => x.Id == added.Id, ct);
            await sp.GetRequiredService<MovieService>().RefreshAsync(m, ct);
            return 0;
        });

        await With(async sp =>
        {
            var db = sp.GetRequiredService<KrakarrDbContext>();
            var m = await db.Movies.Include(x => x.MovieFile).SingleAsync(x => x.Id == added.Id, ct);
            Assert.Null(m.MovieFile);
            Assert.Equal(0, await db.MovieFiles.CountAsync(ct));
            var history = await db.History.Where(h => h.MovieId == m.Id && h.EventType == HistoryEventType.FileDeleted).ToListAsync(ct);
            Assert.Equal(2, history.Count);
            return 0;
        });
    }
}
