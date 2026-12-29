using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Host.ManualImport;
using Krakarr.Host.Tests.Postgres;
using Krakarr.Media.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public abstract class ManualImportTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static int _nextTmdb = 910_000;

    private readonly FakeEngine _engine = new();
    private readonly WebApplicationFactory<Program> _app;
    private readonly KrakarrFactory _factory;
    /// <summary>A folder of this test's own inside the download directory.</summary>
    private readonly string _downloads;
    private readonly string _root = Directory.CreateTempSubdirectory("krakarr-manual").FullName;
    private int _tmdb;

    protected ManualImportTests(KrakarrFactory factory)
    {
        _factory = factory;
        _app = factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<ITorrentEngine>(_engine)));
        _downloads = Path.Combine(factory.ConfigDirectory, "downloads", Guid.NewGuid().ToString("N"));
    }

    private sealed class FakeEngine : ITorrentEngine
    {
        public Dictionary<string, List<(string Path, long Length)>> Files { get; } = [];
        public List<TorrentStatus> Torrents { get; } = [];
        public List<string> Imported { get; } = [];
        public Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Download> AddTorrentAsync(byte[] torrentData, AddTorrentOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PauseAsync(string infoHash) => Task.CompletedTask;
        public Task ResumeAsync(string infoHash) => Task.CompletedTask;
        public Task RemoveAsync(string infoHash, bool deleteData) => Task.CompletedTask;
        public IReadOnlyList<TorrentStatus> GetStatuses() => Torrents;
        public Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string infoHash, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string Path, long Length)>>(Files.GetValueOrDefault(infoHash) ?? []);
        public void MarkImported(string infoHash) => Imported.Add(infoHash);
        public Task<TorrentDetails?> GetDetailsAsync(string infoHash, CancellationToken ct = default) => Task.FromResult<TorrentDetails?>(null);
    }

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_downloads);
        // The factory's database is shared by the tests of the class, so titles are unique.
        _tmdb = Interlocked.Add(ref _nextTmdb, 10);
        await WithDbAsync(async db =>
        {
            db.RootFolders.Add(new RootFolder { Path = _root, MediaType = MediaType.Movie, LibraryId = 1 });
            await db.SaveChangesAsync(Ct);
        });
    }

    public async ValueTask DisposeAsync()
    {
        await WithDbAsync(async db =>
        {
            await db.Downloads.ExecuteDeleteAsync(CancellationToken.None); // clean up even after a cancelled run
            await db.RootFolders.Where(r => r.Path == _root).ExecuteDeleteAsync(CancellationToken.None);
        });
        await _app.DisposeAsync();
        Directory.Delete(_root, true);
        Directory.Delete(_downloads, true);
    }

    private async Task WithDbAsync(Func<KrakarrDbContext, Task> action)
    {
        using var scope = _app.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>());
    }

    /// <summary>A manager signed in to the app with the fake engine, with a generated password so no credential is in the source.</summary>
    private async Task<HttpClient> ManagerAsync()
    {
        var credentials = new { username = $"manager{_tmdb}", password = Guid.NewGuid().ToString("N"), role = "Manager" };
        using var admin = await _factory.AdminClientAsync(Ct);
        (await admin.PostAsJsonAsync("/api/v1/users", credentials, Ct)).EnsureSuccessStatusCode();
        var client = _app.CreateClient(new() { HandleCookies = true });
        (await client.PostAsJsonAsync("/api/v1/auth/login", credentials, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private string Title(string name) => $"{name} {_tmdb}";

    private async Task<int> AddMovieAsync(string name, int? existingQuality = null)
    {
        var movie = new Movie { TmdbId = _tmdb++, Title = Title(name), Year = 2020, Path = Path.Combine(_root, name), LibraryId = 1 };
        await WithDbAsync(async db =>
        {
            movie.QualityProfileId = await db.QualityProfiles.MinAsync(p => p.Id, Ct);
            db.Movies.Add(movie);
            await db.SaveChangesAsync(Ct);
            if (existingQuality is not { } quality) return;
            Write(Path.Combine(movie.Path, "old.mkv"), 99);
            var file = new MovieFile { MovieId = movie.Id, RelativePath = "old.mkv", Size = 99, QualityId = quality };
            db.MovieFiles.Add(file);
            await db.SaveChangesAsync(Ct);
            movie.MovieFileId = file.Id;
            await db.SaveChangesAsync(Ct);
        });
        return movie.Id;
    }

    private async Task<(int Id, List<int> Episodes, string Folder)> AddSeriesAsync(string name)
    {
        var series = new Core.Domain.Series { TmdbId = _tmdb++, Title = Title(name), Year = 2020, Path = Path.Combine(_root, name), LibraryId = 2 };
        series.Seasons.Add(new Season { SeasonNumber = 1 });
        for (var e = 1; e <= 3; e++) series.Episodes.Add(new Episode { SeasonNumber = 1, EpisodeNumber = e, Title = $"Part {e}" });
        series.Episodes.Add(new Episode { SeasonNumber = 2, EpisodeNumber = 1, Title = "Later" });
        await WithDbAsync(async db =>
        {
            series.QualityProfileId = await db.QualityProfiles.MinAsync(p => p.Id, Ct);
            db.Series.Add(series);
            await db.SaveChangesAsync(Ct);
        });
        return (series.Id, series.Episodes.OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).Select(e => e.Id).ToList(), series.Path);
    }

    private static string Write(string path, int bytes = 1000)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    /// <summary>A completed download holding <paramref name="files"/>.</summary>
    private async Task<int> AddDownloadAsync(string name, string? issue, IEnumerable<string> files, int? movieId = null, int? seriesId = null, bool completed = true)
    {
        var download = new Download
        {
            InfoHash = Guid.NewGuid().ToString("N"), Name = name, SavePath = _downloads, MovieId = movieId, SeriesId = seriesId, ImportMessage = issue,
            CompletedAt = completed ? DateTimeOffset.UtcNow : null,
        };
        _engine.Files[download.InfoHash] = files.Select(f => (f, new FileInfo(f).Length)).ToList();
        _engine.Torrents.Add(new TorrentStatus { InfoHash = download.InfoHash, Name = name, Category = "x", SavePath = _downloads, CompletedAt = download.CompletedAt });
        await WithDbAsync(async db =>
        {
            db.Downloads.Add(download);
            await db.SaveChangesAsync(Ct);
        });
        return download.Id;
    }

    private async Task<ManualImportResult> ImportAsync(ManualImportRequest request)
    {
        using var scope = _app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ManualImportService>();
        await service.CheckAsync(request, Ct);
        return await service.ImportAsync(request, null, Ct);
    }

    private static ManualImportFile MovieFile(string path, int movieId, int? quality = null, string? entry = null) =>
        new(path, entry, movieId, null, null, quality ?? Qualities.WebDl1080.Id, null, null);

    private static ManualImportFile EpisodeFile(string path, int seriesId, params int[] episodes) =>
        new(path, null, null, seriesId, episodes, Qualities.WebDl1080.Id, null, null);

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient client, ManualImportRequest request)
    {
        var res = await client.PostAsJsonAsync("/api/v1/manual-import", request, Ct);
        return (res.StatusCode, await res.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Lists_a_failed_download_and_imports_it_with_overrides()
    {
        var client = await ManagerAsync();
        var wrong = await AddMovieAsync("Wrong", Qualities.Bluray2160.Id);
        var right = await AddMovieAsync("Right", Qualities.Bluray2160.Id);
        var video = Write(Path.Combine(_downloads, "rel", "movie.mkv"));
        var id = await AddDownloadAsync("Some.Movie.2020.1080p.WEB-DL.FRENCH-GRP", "Import failed: existing file is better", [video], wrong);

        var scan = await client.GetFromJsonAsync<JsonElement>($"/api/v1/manual-import?downloadId={id}", Ct);
        var file = Assert.Single(scan.GetProperty("files").EnumerateArray().ToList());
        Assert.Equal(wrong, file.GetProperty("movieId").GetInt32());
        Assert.Equal(Qualities.WebDl1080.Id, file.GetProperty("qualityId").GetInt32());
        Assert.Equal("GRP", file.GetProperty("releaseGroup").GetString());
        Assert.Equal("fr", file.GetProperty("languages")[0].GetString());
        Assert.Contains("is better", file.GetProperty("rejections")[0].GetString(), StringComparison.Ordinal);

        var request = new ManualImportRequest(id, null, Move: true, [MovieFile(video, right, Qualities.Bluray1080.Id) with { Languages = ["es"], ReleaseGroup = "MINE" }]);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, request)).Status);
        var result = await ImportAsync(request);
        Assert.Equal((1, 0), (result.Imported, result.Problems.Count));

        Assert.True(File.Exists(video)); // a torrent's file is never moved
        await WithDbAsync(async db =>
        {
            var movie = await db.Movies.Include(m => m.MovieFile).SingleAsync(m => m.Id == right, Ct);
            Assert.Equal((Qualities.Bluray1080.Id, "MINE"), (movie.MovieFile!.QualityId, movie.MovieFile.ReleaseGroup));
            Assert.Equal([Path.Combine(movie.Path, movie.MovieFile.RelativePath)], Directory.GetFiles(movie.Path));
            var download = await db.Downloads.SingleAsync(d => d.Id == id, Ct);
            Assert.True(download.Imported);
            Assert.Null(download.ImportMessage);
            Assert.Equal(right, download.MovieId);
            Assert.Contains(download.InfoHash, _engine.Imported);
            Assert.StartsWith("Manual import", (await db.History.SingleAsync(h => h.MovieId == right, Ct)).Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Imports_a_video_from_inside_an_archive()
    {
        var client = await ManagerAsync();
        var movie = await AddMovieAsync("Packed");
        var archive = Path.Combine(_downloads, "rel", "x.rar");
        RarFixture.Write(archive, ("grp-x.mkv", new byte[4321]));
        var id = await AddDownloadAsync("Unknown.Release.1080p.WEB-DL", null, [archive]);

        var scan = await client.GetFromJsonAsync<JsonElement>($"/api/v1/manual-import?downloadId={id}", Ct);
        var file = Assert.Single(scan.GetProperty("files").EnumerateArray().ToList());
        Assert.Equal((archive, "grp-x.mkv"), (file.GetProperty("path").GetString(), file.GetProperty("archiveEntry").GetString()));
        Assert.Equal(JsonValueKind.Null, file.GetProperty("movieId").ValueKind);

        var missing = await ImportAsync(new(id, null, false, [MovieFile(archive, movie, entry: "other.mkv")]));
        Assert.Contains("not in the archive", Assert.Single(missing.Problems), StringComparison.Ordinal);
        Assert.Equal(1, (await ImportAsync(new(id, null, false, [MovieFile(archive, movie, entry: "grp-x.mkv")]))).Imported);
        await WithDbAsync(async db => Assert.Equal(4321, (await db.MovieFiles.SingleAsync(f => f.MovieId == movie, Ct)).Size));
        Assert.Equal([Path.Combine(_downloads, "rel")], Directory.GetDirectories(_downloads));
    }

    [Fact]
    public async Task Matches_and_moves_the_files_of_a_folder()
    {
        var client = await ManagerAsync();
        var movie = await AddMovieAsync("Loose");
        var (series, episodes, _) = await AddSeriesAsync("Show");
        var movieFile = Write(Path.Combine(_downloads, $"{Title("Loose").Replace(' ', '.')}.2020.1080p.WEB-DL-GRP", "grp.mkv"));
        // The title number is part of the name, so look the movie's own title up rather than guess it.
        string movieTitle = "", showTitle = "";
        await WithDbAsync(async db =>
        {
            movieTitle = (await db.Movies.SingleAsync(m => m.Id == movie, Ct)).Title.Replace(' ', '.');
            showTitle = (await db.Series.SingleAsync(s => s.Id == series, Ct)).Title.Replace(' ', '.');
        });
        var folder = Path.Combine(_downloads, $"{movieTitle}.2020.1080p.WEB-DL-GRP");
        if (folder != Path.GetDirectoryName(movieFile))
        {
            Directory.Move(Path.GetDirectoryName(movieFile)!, folder);
            movieFile = Path.Combine(folder, "grp.mkv");
        }

        var episodeFile = Write(Path.Combine(_downloads, $"{showTitle}.S01E02.720p.HDTV-X.mkv"));
        var seeding = Write(Path.Combine(_downloads, "torrent", $"{showTitle}.S01E03.720p.HDTV-X.mkv"));
        await AddDownloadAsync("torrent", null, [seeding]);

        var scan = await client.GetFromJsonAsync<JsonElement>($"/api/v1/manual-import?path={Uri.EscapeDataString(_downloads)}", Ct);
        var files = scan.GetProperty("files").EnumerateArray().ToDictionary(f => f.GetProperty("path").GetString()!);
        Assert.Equal(3, files.Count);
        Assert.Equal(movie, files[movieFile].GetProperty("movieId").GetInt32());
        Assert.Equal(Qualities.WebDl1080.Id, files[movieFile].GetProperty("qualityId").GetInt32());
        Assert.Equal(series, files[episodeFile].GetProperty("seriesId").GetInt32());
        Assert.Equal("S01E02", files[episodeFile].GetProperty("episodes")[0].GetProperty("code").GetString());
        Assert.Equal(0, files[episodeFile].GetProperty("rejections").GetArrayLength());

        var result = await ImportAsync(new(null, _downloads, Move: true,
            [MovieFile(movieFile, movie), EpisodeFile(episodeFile, series, episodes[1]), EpisodeFile(seeding, series, episodes[2])]));
        Assert.Equal((3, 0), (result.Imported, result.Problems.Count));
        Assert.False(File.Exists(movieFile));
        Assert.False(File.Exists(episodeFile));
        Assert.True(File.Exists(seeding)); // a torrent needs it
    }

    [Fact]
    public async Task Never_loses_selected_files_that_are_already_in_the_series_folder()
    {
        var (series, episodes, folder) = await AddSeriesAsync("Swap");
        // Named the wrong way round: importing the first as episode 2 must not clean up or overwrite the second.
        var first = Write(Path.Combine(folder, "Season 01", "Swap.S01E01.1080p.WEB-DL.mkv"), 111);
        var second = Write(Path.Combine(folder, "Season 01", "Swap.S01E02.1080p.WEB-DL.mkv"), 222);
        var result = await ImportAsync(new(null, folder, Move: true, [EpisodeFile(first, series, episodes[1]), EpisodeFile(second, series, episodes[0])]));
        Assert.Equal((2, 0), (result.Imported, result.Problems.Count));
        await WithDbAsync(async db =>
        {
            var sizes = await db.Episodes.Where(e => e.SeriesId == series && e.EpisodeFileId != null).OrderBy(e => e.EpisodeNumber).Select(e => e.EpisodeFile!.Size).ToListAsync(Ct);
            Assert.Equal([222L, 111L], sizes);
            var paths = await db.EpisodeFiles.Where(f => f.SeriesId == series).Select(f => f.RelativePath).ToListAsync(Ct);
            Assert.All(paths, p => Assert.True(File.Exists(Path.Combine(folder, p))));

            // Now the library's: neither listed nor imported again.
            using var scope = _app.Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ManualImportService>();
            Assert.Empty((await service.ScanAsync(new(null, folder), Ct)).Files);
            var again = await ImportAsync(new(null, folder, Move: true, [EpisodeFile(Path.Combine(folder, paths[0]), series, episodes[2])]));
            Assert.Contains("already in the library", Assert.Single(again.Problems), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_file_already_under_its_final_name_stays_in_place()
    {
        var movie = await AddMovieAsync("Placed");
        await WithDbAsync(async db =>
        {
            var folder = (await db.Movies.SingleAsync(m => m.Id == movie, Ct)).Path;
            var file = Write(Path.Combine(folder, "a.mkv"), 77);
            Assert.Equal(1, (await ImportAsync(new(null, folder, true, [MovieFile(file, movie)]))).Imported);
            var named = Assert.Single(Directory.GetFiles(folder));
            await db.Movies.Where(m => m.Id == movie).ExecuteUpdateAsync(s => s.SetProperty(m => m.MovieFileId, (int?)null), Ct);
            await db.MovieFiles.Where(f => f.MovieId == movie).ExecuteDeleteAsync(Ct);

            Assert.Equal(1, (await ImportAsync(new(null, folder, true, [MovieFile(named, movie)]))).Imported);
            Assert.Equal(77, new FileInfo(named).Length);
        });
    }

    [Fact]
    public async Task Refuses_paths_outside_the_allowed_folders()
    {
        var client = await ManagerAsync();
        var movie = await AddMovieAsync("Guarded");
        var outside = Directory.CreateTempSubdirectory("krakarr-outside").FullName;
        try
        {
            var secret = Write(Path.Combine(outside, "secret.mkv"));
            Write(Path.Combine(_downloads, "ok.mkv"));
            File.CreateSymbolicLink(Path.Combine(_downloads, "link.mkv"), secret);
            foreach (var path in new[] { outside, _factory.ConfigDirectory, "/", Path.Combine(_downloads, "..", ".."), "relative" })
            {
                Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/manual-import?path={Uri.EscapeDataString(path)}", Ct)).StatusCode);
            }

            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/manual-import", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/manual-import?path={Uri.EscapeDataString(Path.Combine(_downloads, "nope"))}", Ct)).StatusCode);
            var scan = await client.GetFromJsonAsync<JsonElement>($"/api/v1/manual-import?path={Uri.EscapeDataString(_downloads)}", Ct);
            Assert.Equal("ok.mkv", Assert.Single(scan.GetProperty("files").EnumerateArray().ToList()).GetProperty("name").GetString());

            foreach (var path in new[] { secret, Path.Combine(_downloads, "link.mkv"), Path.Combine(_downloads, "..", "..", "krakarr.db"), Path.Combine(outside, "x.rar") })
            {
                var entry = path.EndsWith(".rar", StringComparison.Ordinal) ? "a.mkv" : null;
                Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, new(null, _downloads, true, [MovieFile(path, movie, entry: entry)]))).Status);
            }

            // Only the download's own files, wherever else the path may lead.
            var id = await AddDownloadAsync("own", null, [Path.Combine(_downloads, "ok.mkv")]);
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, new(id, null, false, [MovieFile(secret, movie)]))).Status);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public async Task Refuses_choices_that_make_no_sense()
    {
        var client = await ManagerAsync();
        var movie = await AddMovieAsync("Sense");
        var (series, episodes, _) = await AddSeriesAsync("Sensible");
        var a = Write(Path.Combine(_downloads, "a.mkv"));
        var b = Write(Path.Combine(_downloads, "b.mkv"));
        async Task RefusedAsync(string reason, HttpStatusCode status, params ManualImportFile[] files)
        {
            var (code, body) = await PostAsync(client, new(null, _downloads, false, files));
            Assert.Equal(status, code);
            Assert.Contains(reason, body, StringComparison.Ordinal);
        }

        await RefusedAsync("Select between", HttpStatusCode.BadRequest);
        await RefusedAsync("selected twice", HttpStatusCode.BadRequest, MovieFile(a, movie), MovieFile(a, movie));
        await RefusedAsync("same movie or episode", HttpStatusCode.BadRequest, MovieFile(a, movie), MovieFile(b, movie));
        await RefusedAsync("choose a movie or a series", HttpStatusCode.BadRequest, MovieFile(a, movie) with { SeriesId = series });
        await RefusedAsync("movie no longer exists", HttpStatusCode.BadRequest, MovieFile(a, int.MaxValue));
        await RefusedAsync("unknown quality", HttpStatusCode.BadRequest, MovieFile(a, movie, 98765));
        await RefusedAsync("unknown language", HttpStatusCode.BadRequest, MovieFile(a, movie) with { Languages = ["klingon"] });
        await RefusedAsync("Choose the episodes", HttpStatusCode.BadRequest, EpisodeFile(a, series));
        await RefusedAsync("belong to the series", HttpStatusCode.BadRequest, EpisodeFile(a, series, int.MaxValue));
        await RefusedAsync("one season", HttpStatusCode.BadRequest, EpisodeFile(a, series, episodes[0], episodes[3]));

        // Still downloading, or about to be imported automatically.
        await AddDownloadAsync("busy", null, [a], completed: false);
        await RefusedAsync("still being downloaded", HttpStatusCode.Conflict, MovieFile(a, movie));
        var pending = await AddDownloadAsync("pending", null, [b], movie);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/api/v1/manual-import?downloadId={pending}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/manual-import?downloadId=99999999", Ct)).StatusCode);
    }
}

public sealed class ManualImportSqliteTests(KrakarrFactory factory) : ManualImportTests(factory), IClassFixture<KrakarrFactory>;

public sealed class ManualImportPostgresTests : ManualImportTests, IClassFixture<PostgresKrakarrFactory>
{
    public ManualImportPostgresTests(PostgresKrakarrFactory factory) : base(factory) => factory.SkipIfUnavailable();
}
