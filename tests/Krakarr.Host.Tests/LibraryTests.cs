using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Libraries: the navigation's sections (Movies, Series, Anime…), their root folders, and the lists scoped to one.</summary>
public abstract class LibraryTests(KrakarrFactory factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpClient> AdminAsync() => factory.AdminClientAsync(Ct);

    private async Task<T> WithDbAsync<T>(Func<KrakarrDbContext, Task<T>> work)
    {
        using var scope = factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>());
    }

    /// <summary>Removes what a previous test of the class did: back to the two libraries a new database starts with.</summary>
    private Task ResetAsync() => WithDbAsync(async db =>
    {
        await db.Movies.ExecuteDeleteAsync(Ct);
        await db.Series.ExecuteDeleteAsync(Ct);
        await db.RootFolders.ExecuteDeleteAsync(Ct);
        await db.Libraries.ExecuteDeleteAsync(Ct);
        db.Libraries.AddRange(
            new Library { Id = Library.SeededMovies, Name = "Movies", MediaType = MediaType.Movie, Icon = "film", SortOrder = 0 },
            new Library { Id = Library.SeededSeries, Name = "Series", MediaType = MediaType.Series, Icon = "tv", SortOrder = 1 });
        await db.SaveChangesAsync(Ct);
        return 0;
    });

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static string[] Names(JsonElement libraries) => libraries.EnumerateArray().Select(l => l.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task Every_library_can_be_reconfigured_retyped_while_empty_and_deleted()
    {
        await ResetAsync();
        var client = await AdminAsync();
        var libraries = await client.GetFromJsonAsync<JsonElement>("/api/v1/libraries", Ct);
        Assert.Equal(["Movies", "Series"], Names(libraries));
        Assert.Equal(["Movie", "Series"], libraries.EnumerateArray().Select(l => l.GetProperty("mediaType").GetString()));

        var daily = await ReadAsync(await client.PutAsJsonAsync($"/api/v1/libraries/{Library.SeededSeries}",
            new { name = "Talk shows", mediaType = "Series", icon = "tv", defaultNumbering = "Daily" }, Ct));
        Assert.Equal("Daily", daily.GetProperty("defaultNumbering").GetString());

        // The seeded Series library becomes an anime one: settings, not a special kind of library.
        var anime = await ReadAsync(await client.PutAsJsonAsync($"/api/v1/libraries/{Library.SeededSeries}",
            new { name = "Anime", mediaType = "Series", icon = "torii", defaultNumbering = "Absolute", searchCategories = new[] { 5070, 5070 } }, Ct));
        Assert.Equal(("Anime", "Absolute"), (anime.GetProperty("name").GetString(), anime.GetProperty("defaultNumbering").GetString()));
        Assert.Equal([5070], anime.GetProperty("searchCategories").EnumerateArray().Select(c => c.GetInt32()));

        // An empty library can change type, its root folders with it.
        var path = Path.Combine(Path.GetTempPath(), "krakarr-retype-" + Guid.NewGuid().ToString("N"));
        try
        {
            await ReadAsync(await client.PostAsJsonAsync("/api/v1/rootfolders", new { path, libraryId = Library.SeededMovies }, Ct));
            var retyped = await ReadAsync(await client.PutAsJsonAsync($"/api/v1/libraries/{Library.SeededMovies}",
                new { name = "Cartoons", mediaType = "Series", icon = "face-smile" }, Ct));
            Assert.Equal("Series", retyped.GetProperty("mediaType").GetString());
            var folder = (await client.GetFromJsonAsync<JsonElement>("/api/v1/rootfolders", Ct)).EnumerateArray().Single();
            Assert.Equal("Series", folder.GetProperty("mediaType").GetString());
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }

        // Absolute numbering only means something for series; "Library" is a per-series choice.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/libraries/{Library.SeededSeries}",
            new { name = "Anime", mediaType = "Series", icon = "torii", defaultNumbering = "Library" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/libraries/{Library.SeededSeries}",
            new { name = "Anime", mediaType = "Series", icon = "torii", searchCategories = new[] { -1 } }, Ct)).StatusCode);

        // Any empty library can go, including the seeded ones.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/libraries/{Library.SeededMovies}", Ct)).StatusCode);
        Assert.Equal(["Anime"], Names(await client.GetFromJsonAsync<JsonElement>("/api/v1/libraries", Ct)));
    }

    [Fact]
    public async Task A_library_with_titles_keeps_its_type()
    {
        await ResetAsync();
        var client = await AdminAsync();
        await WithDbAsync(async db =>
        {
            var profile = await db.QualityProfiles.FirstAsync(Ct);
            db.Movies.Add(new Movie { Title = "Alien", TmdbId = 348, Path = "/movies/Alien", QualityProfileId = profile.Id });
            return await db.SaveChangesAsync(Ct);
        });
        var retype = await client.PutAsJsonAsync($"/api/v1/libraries/{Library.SeededMovies}", new { name = "Movies", mediaType = "Series", icon = "film" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, retype.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/v1/libraries/{Library.SeededMovies}", Ct)).StatusCode);
        // Other settings still change.
        var renamed = await ReadAsync(await client.PutAsJsonAsync($"/api/v1/libraries/{Library.SeededMovies}",
            new { name = "Films", mediaType = "Movie", icon = "film", searchCategories = new[] { 2040 } }, Ct));
        Assert.Equal(1, renamed.GetProperty("itemCount").GetInt32());
    }

    [Fact]
    public async Task Creates_an_anime_library_with_its_own_root_folder()
    {
        await ResetAsync();
        var client = await AdminAsync();
        var anime = await ReadAsync(await client.PostAsJsonAsync("/api/v1/libraries",
            new { name = "Anime", mediaType = "Series", icon = "torii", defaultNumbering = "Absolute", searchCategories = new[] { 5070 }, defaultMonitor = "Future" }, Ct));
        var id = anime.GetProperty("id").GetInt32();
        Assert.True(id > Library.SeededSeries);
        Assert.Equal("torii", anime.GetProperty("icon").GetString());
        Assert.Equal("Future", anime.GetProperty("defaultMonitor").GetString());

        var path = Path.Combine(Path.GetTempPath(), "krakarr-anime-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The library's type wins over the one in the request.
            var folder = await ReadAsync(await client.PostAsJsonAsync("/api/v1/rootfolders", new { path, mediaType = "Movie", libraryId = id }, Ct));
            Assert.Equal(id, folder.GetProperty("libraryId").GetInt32());
            Assert.Equal("Series", folder.GetProperty("mediaType").GetString());
            var listed = (await client.GetFromJsonAsync<JsonElement>("/api/v1/libraries", Ct)).EnumerateArray().Single(l => l.GetProperty("id").GetInt32() == id);
            Assert.Equal([folder.GetProperty("id").GetInt32()], listed.GetProperty("rootFolderIds").EnumerateArray().Select(x => x.GetInt32()));

            // Nested root folders would make a title's library ambiguous.
            var nested = await client.PostAsJsonAsync("/api/v1/rootfolders", new { path = Path.Combine(path, "inner"), libraryId = id }, Ct);
            Assert.Equal(HttpStatusCode.Conflict, nested.StatusCode);

            // Without a library, folders join the first library of their type, as before.
            var plain = await ReadAsync(await client.PostAsJsonAsync("/api/v1/rootfolders", new { path = path + "-movies", mediaType = "Movie" }, Ct));
            Assert.Equal(Library.SeededMovies, plain.GetProperty("libraryId").GetInt32());
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            if (Directory.Exists(path + "-movies")) Directory.Delete(path + "-movies", true);
        }

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/v1/libraries", new { name = "anime", mediaType = "Movie", icon = "film" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/libraries", new { name = "Bad icon", mediaType = "Movie", icon = "<svg>" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/libraries", new { name = " ", mediaType = "Movie", icon = "film" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Lists_titles_per_library_and_moves_them_between_libraries()
    {
        await ResetAsync();
        var client = await AdminAsync();
        var animeId = (await ReadAsync(await client.PostAsJsonAsync("/api/v1/libraries", new { name = "Anime", mediaType = "Series", icon = "torii", defaultNumbering = "Absolute" }, Ct)))
            .GetProperty("id").GetInt32();
        var (frieren, office) = await WithDbAsync(async db =>
        {
            var profile = await db.QualityProfiles.FirstAsync(Ct);
            var a = new Core.Domain.Series { Title = "Frieren", TmdbId = 209867, Path = "/anime/Frieren", QualityProfileId = profile.Id, LibraryId = animeId };
            var b = new Core.Domain.Series { Title = "The Office", TmdbId = 2316, Path = "/tv/The Office", QualityProfileId = profile.Id }; // default library
            db.Series.AddRange(a, b);
            await db.SaveChangesAsync(Ct);
            return (a.Id, b.Id);
        });

        async Task<string[]> Titles(string query) =>
            (await client.GetFromJsonAsync<JsonElement>($"/api/v1/series?{query}", Ct)).GetProperty("items").EnumerateArray()
                .Select(s => s.GetProperty("title").GetString()!).ToArray();

        Assert.Equal(["Frieren"], await Titles($"library={animeId}"));
        Assert.Equal(["The Office"], await Titles($"library={Library.SeededSeries}"));
        Assert.Equal(["Frieren", "The Office"], await Titles(""));
        Assert.Equal([frieren], (await client.GetFromJsonAsync<int[]>($"/api/v1/series/ids?library={animeId}", Ct))!);
        // LibraryTotal counts the library, not the whole collection.
        var filtered = await client.GetFromJsonAsync<JsonElement>($"/api/v1/series?library={animeId}&q=zzz", Ct);
        Assert.Equal((0, 1), (filtered.GetProperty("total").GetInt32(), filtered.GetProperty("libraryTotal").GetInt32()));
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>("/api/v1/libraries", Ct)).EnumerateArray()
            .Single(l => l.GetProperty("id").GetInt32() == animeId).GetProperty("itemCount").GetInt32());

        // A library with titles can't be deleted.
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/v1/libraries/{animeId}", Ct)).StatusCode);

        // Bulk move into Anime; libraries of the other type are refused.
        var bulk = await client.PutAsJsonAsync("/api/v1/series/bulk", new { ids = new[] { office }, libraryId = animeId }, Ct);
        Assert.Equal(HttpStatusCode.OK, bulk.StatusCode);
        Assert.Equal(["Frieren", "The Office"], await Titles($"library={animeId}"));
        var wrongType = await client.PutAsJsonAsync("/api/v1/series/bulk", new { ids = new[] { office }, libraryId = Library.SeededMovies }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);

        // And back with the edit form.
        var series = await client.GetFromJsonAsync<JsonElement>($"/api/v1/series/{office}", Ct);
        Assert.Equal(animeId, series.GetProperty("libraryId").GetInt32());
        var update = await client.PutAsJsonAsync($"/api/v1/series/{office}",
            new { monitored = true, qualityProfileId = series.GetProperty("qualityProfileId").GetInt32(), seasonFolder = true, libraryId = Library.SeededSeries }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);
        Assert.Equal(["The Office"], await Titles($"library={Library.SeededSeries}"));

        // Numbering is the library's unless the series sets its own.
        var frierenDto = await client.GetFromJsonAsync<JsonElement>($"/api/v1/series/{frieren}", Ct);
        Assert.Equal(("Library", true), (frierenDto.GetProperty("numbering").GetString(), frierenDto.GetProperty("absoluteNumbering").GetBoolean()));
        var officeDto = await client.GetFromJsonAsync<JsonElement>($"/api/v1/series/{office}", Ct);
        Assert.False(officeDto.GetProperty("absoluteNumbering").GetBoolean());
        var absolute = await client.PutAsJsonAsync($"/api/v1/series/{office}",
            new { monitored = true, qualityProfileId = series.GetProperty("qualityProfileId").GetInt32(), seasonFolder = true, numbering = "Absolute" }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, absolute.StatusCode);
        officeDto = await client.GetFromJsonAsync<JsonElement>($"/api/v1/series/{office}", Ct);
        Assert.Equal(("Absolute", true), (officeDto.GetProperty("numbering").GetString(), officeDto.GetProperty("absoluteNumbering").GetBoolean()));
        Assert.Equal(Library.SeededSeries, officeDto.GetProperty("libraryId").GetInt32()); // left out = kept

        // Continuous numbering is a choice of its own, kept when left out.
        async Task<JsonElement> UpdateOffice(object extra)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/v1/series/{office}", extra, Ct)).StatusCode);
            return await client.GetFromJsonAsync<JsonElement>($"/api/v1/series/{office}", Ct);
        }

        var profileId = series.GetProperty("qualityProfileId").GetInt32();
        Assert.False(officeDto.GetProperty("continuousNumbering").GetBoolean());
        officeDto = await UpdateOffice(new { monitored = true, qualityProfileId = profileId, seasonFolder = true, continuousNumbering = true });
        Assert.True(officeDto.GetProperty("continuousNumbering").GetBoolean());
        Assert.Equal("Absolute", officeDto.GetProperty("numbering").GetString());
        officeDto = await UpdateOffice(new { monitored = true, qualityProfileId = profileId, seasonFolder = true });
        Assert.True(officeDto.GetProperty("continuousNumbering").GetBoolean());

        // Once empty, it can go, with its root folders.
        await client.PutAsJsonAsync("/api/v1/series/bulk", new { ids = new[] { frieren }, libraryId = Library.SeededSeries }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/libraries/{animeId}", Ct)).StatusCode);
        Assert.Equal(["Movies", "Series"], Names(await client.GetFromJsonAsync<JsonElement>("/api/v1/libraries", Ct)));
    }

    [Fact]
    public async Task Reorders_the_navigation()
    {
        await ResetAsync();
        var client = await AdminAsync();
        var anime = (await ReadAsync(await client.PostAsJsonAsync("/api/v1/libraries", new { name = "Anime", mediaType = "Series", icon = "torii" }, Ct)))
            .GetProperty("id").GetInt32();
        Assert.Equal(["Movies", "Series", "Anime"], Names(await client.GetFromJsonAsync<JsonElement>("/api/v1/libraries", Ct)));
        var reordered = await ReadAsync(await client.PutAsJsonAsync("/api/v1/libraries/order", new { ids = new[] { anime, Library.SeededMovies } }, Ct));
        Assert.Equal(["Anime", "Movies", "Series"], Names(reordered));
    }
}

public sealed class LibrarySqliteTests(KrakarrFactory factory) : LibraryTests(factory), IClassFixture<KrakarrFactory>;

public sealed class LibraryPostgresTests : LibraryTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public LibraryPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
