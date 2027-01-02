using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>The recycle bin setting, and what the API moves there.</summary>
public sealed class RecycleBinTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>, IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("krakarr-recycle").FullName;

    public void Dispose() => Directory.Delete(_data, recursive: true);

    private string Touch(string relative)
    {
        var path = Path.Combine(_data, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "video");
        return path;
    }

    private static Task<HttpResponseMessage> SaveAsync(HttpClient client, string? bin, int days, CancellationToken ct) =>
        client.PutAsJsonAsync("/api/v1/settings/media", new MediaManagementSettings { RecycleBinPath = bin, RecycleBinCleanupDays = days }, ct);

    [Fact]
    public async Task Validates_the_setting_and_keeps_root_folders_out_of_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        var root = Path.Combine(_data, "media", "movies");
        (await client.PostAsJsonAsync("/api/v1/rootfolders", new { path = root }, ct)).EnsureSuccessStatusCode();

        var alias = Path.Combine(_data, "alias");
        Directory.CreateSymbolicLink(alias, root);
        foreach (var bad in new[] { "/", "/etc/recycle", "/data\0", Path.Combine(factory.ConfigDirectory, "bin"), Path.Combine(alias, "bin"), root, Path.Combine(root, "bin"), Path.Combine(root, "x", "..", "bin"), Path.Combine(_data, "media"), "relative/bin", Path.Combine(Touch("a-file"), "bin") })
            Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(client, bad, 7, ct)).StatusCode);
        var bin = Path.Combine(_data, "bin");
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(client, bin, -1, ct)).StatusCode);

        var saved = await SaveAsync(client, $" {bin}/ ", 7, ct);
        saved.EnsureSuccessStatusCode();
        Assert.Equal(bin, (await saved.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("recycleBinPath").GetString());
        Assert.True(Directory.Exists(bin));

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/v1/rootfolders", new { path = Path.Combine(bin, "movies") }, ct)).StatusCode);

        var cleared = await SaveAsync(client, " ", 7, ct);
        cleared.EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Null, (await cleared.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("recycleBinPath").ValueKind);
    }

    [Fact]
    public async Task Refuses_a_continuous_format_without_a_readable_number()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        var response = await client.PutAsJsonAsync("/api/v1/settings/media", new MediaManagementSettings { ContinuousEpisodeFileFormat = "{Series Title} - {Episode Title}" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        response = await client.PutAsJsonAsync("/api/v1/settings/media", new MediaManagementSettings { DailyEpisodeFileFormat = "{Series Title} - {Episode Title}" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Deleted_files_and_titles_go_to_the_bin_until_the_cleanup_removes_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        var root = Path.Combine(_data, "library");
        var bin = Path.Combine(_data, "bin");
        (await client.PostAsJsonAsync("/api/v1/rootfolders", new { path = root }, ct)).EnsureSuccessStatusCode();
        (await SaveAsync(client, bin, 7, ct)).EnsureSuccessStatusCode();
        Touch("library/Film (2001)/Film.mkv");
        Touch("library/Film (2001)/poster.jpg");
        Touch("library/Show/Season 01/S01E01.mkv");
        Touch("library/Show/Season 01/S01E02.mkv");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
        var movie = new Movie { TmdbId = 91_001, Title = "Film", SortTitle = "film", Year = 2001, Path = Path.Combine(root, "Film (2001)"), QualityProfileId = profile };
        var series = new Core.Domain.Series { TvdbId = 92_001, Title = "Show", SortTitle = "show", Year = 2010, Path = Path.Combine(root, "Show"), QualityProfileId = profile };
        db.AddRange(movie, series);
        await db.SaveChangesAsync(ct);
        var movieFile = new MovieFile { MovieId = movie.Id, RelativePath = "Film.mkv", Size = 5, QualityId = Qualities.Bluray1080.Id };
        var episodeFile = new EpisodeFile { SeriesId = series.Id, SeasonNumber = 1, RelativePath = Path.Combine("Season 01", "S01E01.mkv"), Size = 5, QualityId = Qualities.Hdtv720.Id };
        db.AddRange(movieFile, episodeFile);
        await db.SaveChangesAsync(ct);

        (await client.DeleteAsync($"/api/v1/moviefiles/{movieFile.Id}", ct)).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/v1/movies/{movie.Id}?deleteFiles=true", ct)).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/v1/episodefiles/{episodeFile.Id}", ct)).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/v1/series/{series.Id}/untrackedfiles/Season%2001/S01E02.mkv", ct)).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/v1/series/{series.Id}?deleteFiles=true", ct)).EnsureSuccessStatusCode();

        Assert.Empty(Directory.GetFileSystemEntries(root));
        var day = Assert.Single(Directory.GetDirectories(bin));
        Assert.Equal(["Film (2001) (2)/poster.jpg", "Film (2001)/Film.mkv", "Show/Season 01/S01E01.mkv", "Show/Season 01/S01E02.mkv"],
            Directory.GetFiles(day, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(day, f).Replace('\\', '/')).Order(StringComparer.Ordinal));

        Touch("bin/2020-01-01/Old/old.mkv");
        var task = ActivatorUtilities.CreateInstance<RecycleBinCleanupTask>(scope.ServiceProvider);
        Assert.NotNull(await task.GetIntervalAsync(ct));
        await task.ExecuteAsync(ct);
        Assert.Equal([day], Directory.GetDirectories(bin));

        (await SaveAsync(client, bin, 0, ct)).EnsureSuccessStatusCode();
        Assert.Null(await task.GetIntervalAsync(ct));
    }
}
