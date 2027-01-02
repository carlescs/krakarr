using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.MediaServers;
using Krakarr.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Movies.Tests;

public sealed class MovieOrganizerPlanTests
{
    private static readonly MediaManagementSettings Media = new();

    private static Movie Heat(string? relativePath) => new()
    {
        TmdbId = 949,
        Title = "Heat",
        Year = 1995,
        Path = "/movies/heat",
        MovieFile = relativePath is null ? null : new MovieFile { Id = 7, RelativePath = relativePath, QualityId = Qualities.Bluray1080.Id },
    };

    [Theory]
    [InlineData(null)]
    [InlineData("Heat (1995) [Bluray-1080p].mkv")]
    public void Plans_nothing_without_a_file_or_when_it_matches(string? relativePath) =>
        Assert.Null(MovieOrganizer.Plan(Heat(relativePath), Media));

    [Fact]
    public void Plans_the_configured_name_directly_in_the_movie_folder() =>
        Assert.Equal(new MovieOrganizeItem(7, Path.Combine("sub", "heat.MKV"), "Heat (1995) [Bluray-1080p].mkv"),
            MovieOrganizer.Plan(Heat(Path.Combine("sub", "heat.MKV")), Media));

    [Fact]
    public void Keeps_the_file_name_when_renaming_is_off()
    {
        var media = Media with { RenameFiles = false };
        Assert.Null(MovieOrganizer.Plan(Heat("heat.mkv"), media));
        Assert.Equal("heat.mkv", MovieOrganizer.Plan(Heat(Path.Combine("sub", "heat.mkv")), media)!.New);
    }
}

/// <summary>Organizes real files on disk against an in-memory database.</summary>
public sealed class MovieOrganizerTests : IAsyncLifetime
{
    private const string NewName = "Heat (1995) [Bluray-1080p]";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-organize-movies");
    private readonly RecordingNotifier _mediaServers = new();
    private ServiceProvider _services = null!;
    private int _movieId;

    private string OldFolder => Path.Combine(_root.FullName, "heat");
    private string NewFolder => Path.Combine(_root.FullName, "Heat (1995)");

    private sealed class RecordingNotifier : IMediaServerNotifier
    {
        public List<string> Paths { get; } = [];
        public void PathChanged(string path) => Paths.Add(path);
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddSingleton<IEventHub, NullEventHub>();
        services.AddSingleton<IMediaServerNotifier>(_mediaServers);
        services.AddScoped<MovieOrganizer>();
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.RootFolders.Add(new RootFolder { Path = _root.FullName, MediaType = MediaType.Movie });
        var movie = NewMovie(949, OldFolder);
        db.Movies.Add(movie);
        await db.SaveChangesAsync();
        _movieId = movie.Id;

        var video = Path.Combine(OldFolder, "sub", "heat.1995.mkv");
        var subtitle = Path.Combine(OldFolder, "sub", "heat.1995.en.srt");
        Directory.CreateDirectory(Path.GetDirectoryName(video)!);
        await File.WriteAllBytesAsync(video, new byte[16]);
        await File.WriteAllBytesAsync(subtitle, new byte[16]);
        var file = new MovieFile { MovieId = movie.Id, RelativePath = Path.Combine("sub", "heat.1995.mkv"), QualityId = Qualities.Bluray1080.Id };
        db.MovieFiles.Add(file);
        await db.SaveChangesAsync();
        movie.MovieFileId = file.Id;
        db.SubtitleFiles.Add(new SubtitleFile { MovieFileId = file.Id, Language = "en", Path = subtitle, Provider = "disk" });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        _root.Delete(true);
    }

    private static Movie NewMovie(int tmdbId, string path) => new()
    {
        TmdbId = tmdbId,
        Title = "Heat",
        Year = 1995,
        Path = path,
        QualityProfile = new QualityProfile { Name = $"HD {tmdbId}", AllowedQualityIds = [Qualities.Bluray1080.Id], CutoffQualityId = Qualities.Bluray1080.Id },
    };

    private async Task<string> OrganizeAsync(bool renameFolder)
    {
        using var scope = _services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MovieOrganizer>().OrganizeAsync(_movieId, renameFolder, TestContext.Current.CancellationToken);
    }

    private async Task<MovieOrganizePreview?> PreviewAsync()
    {
        using var scope = _services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MovieOrganizer>().PreviewAsync(_movieId, TestContext.Current.CancellationToken);
    }

    private async Task<(Movie Movie, SubtitleFile Subtitle)> StoredAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var ct = TestContext.Current.CancellationToken;
        return (await db.Movies.Include(m => m.MovieFile).SingleAsync(m => m.Id == _movieId, ct), await db.SubtitleFiles.SingleAsync(ct));
    }

    private async Task<List<(string Title, string? Message)>> HistoryAsync()
    {
        using var scope = _services.CreateScope();
        var entries = await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().History
            .Where(h => h.MovieId == _movieId && h.EventType == HistoryEventType.Renamed).OrderBy(h => h.Id).ToListAsync(TestContext.Current.CancellationToken);
        return entries.ConvertAll(h => (h.SourceTitle, h.Message));
    }

    [Fact]
    public async Task Renames_file_subtitles_and_movie_folder()
    {
        var preview = await PreviewAsync();
        Assert.Equal(NewFolder, preview!.NewPath);
        Assert.Equal(NewName + ".mkv", Assert.Single(preview.Files).New);

        Assert.DoesNotContain("skipped", await OrganizeAsync(renameFolder: true));

        var (movie, subtitle) = await StoredAsync();
        Assert.Equal(NewFolder, movie.Path);
        Assert.Equal(NewName + ".mkv", movie.MovieFile!.RelativePath);
        Assert.Equal(Path.Combine(NewFolder, NewName + ".en.srt"), subtitle.Path);
        Assert.False(Directory.Exists(OldFolder));
        // The emptied subfolder is gone too.
        Assert.Equal([subtitle.Path, Path.Combine(NewFolder, NewName + ".mkv")],
            Directory.EnumerateFileSystemEntries(NewFolder).Order(StringComparer.Ordinal));
        Assert.Equal([OldFolder, NewFolder], _mediaServers.Paths.Distinct());

        Assert.Equal([("Heat (1995)", "Folder renamed from heat"), (NewName + ".mkv", $"Renamed from {Path.Combine("sub", "heat.1995.mkv")}")], await HistoryAsync());

        var again = await PreviewAsync();
        Assert.Null(again!.NewPath);
        Assert.Empty(again.Files);
        Assert.Contains("already organized", await OrganizeAsync(renameFolder: true));
        Assert.Equal(2, (await HistoryAsync()).Count);
    }

    [Fact]
    public async Task Keeps_the_movie_folder_when_not_asked_to_rename_it()
    {
        await OrganizeAsync(renameFolder: false);
        var (movie, _) = await StoredAsync();
        Assert.Equal(OldFolder, movie.Path);
        Assert.True(File.Exists(Path.Combine(OldFolder, NewName + ".mkv")));
    }

    [Fact]
    public async Task Never_overwrites_a_file_that_has_the_name()
    {
        await File.WriteAllTextAsync(Path.Combine(OldFolder, NewName + ".mkv"), "other", TestContext.Current.CancellationToken);

        Assert.Contains("already exists", await OrganizeAsync(renameFolder: false));
        Assert.Empty(await HistoryAsync());

        var (movie, _) = await StoredAsync();
        Assert.True(File.Exists(Path.Combine(OldFolder, movie.MovieFile!.RelativePath)));
        Assert.Equal("other", await File.ReadAllTextAsync(Path.Combine(OldFolder, NewName + ".mkv"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Leaves_the_folder_when_another_movie_uses_the_target()
    {
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            db.Movies.Add(NewMovie(950, NewFolder)); // not downloaded yet, so its folder isn't on disk
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        Assert.Contains("another movie already uses", await OrganizeAsync(renameFolder: true));

        var (movie, _) = await StoredAsync();
        Assert.Equal(OldFolder, movie.Path);
        Assert.True(File.Exists(Path.Combine(OldFolder, NewName + ".mkv")));
    }

    private async Task<T> WithOrganizerAsync<T>(Func<MovieOrganizer, Task<T>> action)
    {
        using var scope = _services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<MovieOrganizer>());
    }

    /// <summary>Adds movies whose file and folder need renaming; returns their ids.</summary>
    private async Task<List<int>> AddMoviesAsync(int count)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var ids = new List<int>();
        foreach (var i in Enumerable.Range(1, count))
        {
            var movie = NewMovie(1000 + i, Path.Combine(_root.FullName, $"film{i}"));
            movie.Title = $"Film {i}";
            db.Movies.Add(movie);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var file = new MovieFile { MovieId = movie.Id, RelativePath = "film.mkv", QualityId = Qualities.Bluray1080.Id };
            db.MovieFiles.Add(file);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            movie.MovieFileId = file.Id;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            Directory.CreateDirectory(movie.Path);
            await File.WriteAllBytesAsync(Path.Combine(movie.Path, "film.mkv"), new byte[16], TestContext.Current.CancellationToken);
            ids.Add(movie.Id);
        }

        return ids;
    }

    [Fact]
    public async Task Organizes_several_movies_and_reports_the_ones_it_skips()
    {
        var ct = TestContext.Current.CancellationToken;
        List<int> ids = [_movieId, .. await AddMoviesAsync(2), 999_999]; // the last one doesn't exist
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "film1", "Film 1 (1995) [Bluray-1080p].mkv"), "other", ct);

        var preview = await WithOrganizerAsync(o => o.PreviewManyAsync(ids, ct));
        Assert.Equal((3, 3, 3, 3), (preview.Checked, preview.Titles, preview.Folders, preview.Files));
        Assert.Equal(["Heat", "Film 1", "Film 2"], preview.Items.Select(i => i.Title));
        Assert.Equal((NewFolder, NewName + ".mkv"), (preview.Items[0].NewPath, Assert.Single(preview.Items[0].Files).New));

        var progress = new List<int>();
        var result = await WithOrganizerAsync(o => o.OrganizeManyAsync(ids, renameFolder: false, progress.Add, ct));
        Assert.Equal((2, false), (result.Organized, result.Cancelled));
        Assert.Contains("already exists", Assert.Single(result.Problems));
        Assert.StartsWith("Organized 2 movie(s); 1 failed: Film 1: ", result.Summary);
        Assert.Equal(ids.Count, progress[^1]);
        Assert.Equal(progress.Order(), progress);
        Assert.True(File.Exists(Path.Combine(OldFolder, NewName + ".mkv")));
        Assert.True(File.Exists(Path.Combine(_root.FullName, "film2", "Film 2 (1995) [Bluray-1080p].mkv")));

        // Only folders (and the file that was skipped) are left.
        preview = await WithOrganizerAsync(o => o.PreviewManyAsync(ids, ct));
        Assert.Equal((3, 3, 1), (preview.Titles, preview.Folders, preview.Files));
        await WithOrganizerAsync(o => o.OrganizeManyAsync(ids, renameFolder: true, ct: ct));
        Assert.True(Directory.Exists(NewFolder));
        Assert.True(File.Exists(Path.Combine(_root.FullName, "Film 2 (1995)", "Film 2 (1995) [Bluray-1080p].mkv")));

        var again = await WithOrganizerAsync(o => o.OrganizeManyAsync([_movieId], renameFolder: true, ct: ct));
        Assert.Equal("Already organized", again.Summary);
    }

    [Fact]
    public async Task Stops_between_movies_when_cancelled()
    {
        var ids = await AddMoviesAsync(3);
        using var cancel = new CancellationTokenSource();

        var result = await WithOrganizerAsync(o => o.OrganizeManyAsync(ids, renameFolder: true, _ => cancel.Cancel(), cancel.Token));

        Assert.Equal((1, true), (result.Organized, result.Cancelled));
        Assert.True(File.Exists(Path.Combine(_root.FullName, "Film 1 (1995)", "Film 1 (1995) [Bluray-1080p].mkv")));
        Assert.True(File.Exists(Path.Combine(_root.FullName, "film2", "film.mkv")));
    }

    [Fact]
    public async Task Caps_the_changes_a_preview_lists_but_counts_them_all()
    {
        var ids = await AddMoviesAsync(LibraryOrganizer.MaxPreviewItems + 1);
        var preview = await WithOrganizerAsync(o => o.PreviewManyAsync(ids, TestContext.Current.CancellationToken));
        Assert.Equal((ids.Count, LibraryOrganizer.MaxPreviewItems), (preview.Titles, preview.Items.Count));
    }
}
