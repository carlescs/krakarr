using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Previewing and organizing a movie through the API.</summary>
public sealed class MovieOrganizeTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Previews_the_rename_and_queues_it()
    {
        var id = await AddMovieAsync("/movies/heat");
        var client = await factory.AdminClientAsync(Ct);
        var url = $"/api/v1/movies/{id}/organize";

        var preview = await client.GetFromJsonAsync<JsonElement>(url, Ct);
        var file = Assert.Single(preview.GetProperty("files").EnumerateArray());
        Assert.Equal("heat.mkv", file.GetProperty("existing").GetString());
        Assert.Equal("Heat (1995) [Bluray-1080p].mkv", file.GetProperty("new").GetString());

        // The test host runs no background services, so the queued rename itself is covered by MovieOrganizerTests.
        using var started = await client.PostAsJsonAsync(url, new { renameFolder = false }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.Equal("Organize: Heat", (await started.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Answers_not_found_for_an_unknown_movie()
    {
        var client = await factory.AdminClientAsync(Ct);
        using var preview = await client.GetAsync("/api/v1/movies/999999/organize", Ct);
        using var organize = await client.PostAsJsonAsync("/api/v1/movies/999999/organize", new { renameFolder = true }, Ct);
        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (preview.StatusCode, organize.StatusCode));
    }

    [Fact]
    public async Task Previews_and_queues_a_selection_as_a_background_task()
    {
        var id = await AddMovieAsync("/movies/heat-bulk", tmdbId: 950);
        var client = await factory.AdminClientAsync(Ct);

        using var previewed = await client.PostAsJsonAsync("/api/v1/movies/bulk/organize/preview", new { ids = new[] { id, 999_999 } }, Ct);
        var preview = await previewed.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal((1, 1), (preview.GetProperty("checked").GetInt32(), preview.GetProperty("files").GetInt32()));
        Assert.Equal("Heat", Assert.Single(preview.GetProperty("items").EnumerateArray()).GetProperty("title").GetString());

        using var started = await client.PostAsJsonAsync("/api/v1/movies/bulk/organize", new { ids = new[] { id }, renameFolder = true }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.Equal("Organize: 1 movie(s)", (await started.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("name").GetString());
        var tasks = await client.GetFromJsonAsync<JsonElement>("/api/v1/system/background-tasks", Ct);
        var task = Assert.Single(tasks.EnumerateArray(), t => t.GetProperty("kind").GetString() == "organize");
        Assert.True(task.GetProperty("canCancel").GetBoolean());
    }

    [Fact]
    public async Task Rejects_an_empty_selection_and_unknown_movies()
    {
        var client = await factory.AdminClientAsync(Ct);
        using var empty = await client.PostAsJsonAsync("/api/v1/movies/bulk/organize", new { ids = Array.Empty<int>() }, Ct);
        using var emptyPreview = await client.PostAsJsonAsync("/api/v1/movies/bulk/organize/preview", new { ids = Array.Empty<int>() }, Ct);
        using var unknown = await client.PostAsJsonAsync("/api/v1/movies/bulk/organize", new { ids = new[] { 999_999 } }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.NotFound), (empty.StatusCode, emptyPreview.StatusCode, unknown.StatusCode));
    }

    private async Task<int> AddMovieAsync(string path, int tmdbId = 949)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var profile = await db.QualityProfiles.Select(p => p.Id).FirstAsync(Ct);
        var movie = new Movie { TmdbId = tmdbId, Title = "Heat", Year = 1995, Path = path, QualityProfileId = profile };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(Ct);
        var file = new MovieFile { MovieId = movie.Id, RelativePath = "heat.mkv", Size = 16, QualityId = Qualities.Bluray1080.Id };
        db.MovieFiles.Add(file);
        await db.SaveChangesAsync(Ct);
        movie.MovieFileId = file.Id;
        await db.SaveChangesAsync(Ct);
        return movie.Id;
    }
}
