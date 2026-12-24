using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public abstract class WantedTests(KrakarrFactory factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One movie and one episode for every reason to be on a list, or off it. Returns the episode ids by title.</summary>
    private async Task<Dictionary<string, int>> SeedAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Downloads.ExecuteDeleteAsync(Ct);
        await db.Movies.ExecuteDeleteAsync(Ct);
        await db.Series.ExecuteDeleteAsync(Ct);
        await db.QualityProfiles.Where(p => p.Name.StartsWith("Test ")).ExecuteDeleteAsync(Ct);

        QualityProfile Profile(string name, bool upgrade = true, int cutoffScore = 0, params ProfileFormatScore[] scores) => new()
        {
            Name = "Test " + name, AllowedQualityIds = [Qualities.WebDl720.Id, Qualities.Bluray1080.Id], CutoffQualityId = Qualities.Bluray1080.Id,
            UpgradeAllowed = upgrade, CutoffFormatScore = cutoffScore, FormatScores = [.. scores],
        };
        var plain = Profile("plain");
        var keep = Profile("keep", upgrade: false);
        var scored = Profile("scored", cutoffScore: 100, scores: new ProfileFormatScore(77, 100));
        db.QualityProfiles.AddRange(plain, keep, scored);
        await db.SaveChangesAsync(Ct);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var tmdb = 9000;
        async Task MovieAsync(string title, QualityProfile profile, Quality? quality = null, bool monitored = true, DateOnly? cinemas = null, List<int>? formats = null)
        {
            var movie = new Movie
            {
                TmdbId = ++tmdb, Title = title, SortTitle = title.ToLowerInvariant(), Year = 2000 + (tmdb - 9000), Path = "/m/" + title, QualityProfileId = profile.Id,
                Monitored = monitored, InCinemas = cinemas, Status = cinemas is null ? MovieStatus.Released : MovieStatus.Announced,
            };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(Ct);
            if (quality is null) return;
            var file = new MovieFile { MovieId = movie.Id, RelativePath = "f.mkv", QualityId = quality.Id, CustomFormatIds = formats ?? [] };
            db.MovieFiles.Add(file);
            await db.SaveChangesAsync(Ct);
            movie.MovieFileId = file.Id;
            await db.SaveChangesAsync(Ct);
        }

        await MovieAsync("Zulu gone", plain);
        await MovieAsync("Alpha gone", plain);
        await MovieAsync("Ignored", plain, monitored: false);
        await MovieAsync("Not out", plain, cinemas: today.AddDays(30));
        await MovieAsync("Low", plain, Qualities.WebDl720);
        await MovieAsync("Good", plain, Qualities.Bluray1080);
        await MovieAsync("Low but kept", keep, Qualities.WebDl720);
        await MovieAsync("Good, low score", scored, Qualities.Bluray1080);
        await MovieAsync("Good, high score", scored, Qualities.Bluray1080, formats: [77]);

        var show = new Core.Domain.Series { TmdbId = ++tmdb, Title = "Dark", SortTitle = "dark", Year = 2017, Path = "/s/dark", QualityProfileId = plain.Id };
        var off = new Core.Domain.Series { TmdbId = ++tmdb, Title = "Off", SortTitle = "off", Year = 2018, Path = "/s/off", QualityProfileId = plain.Id, Monitored = false };
        db.Series.AddRange(show, off);
        await db.SaveChangesAsync(Ct);
        var low = new EpisodeFile { SeriesId = show.Id, SeasonNumber = 1, RelativePath = "1.mkv", QualityId = Qualities.WebDl720.Id };
        var good = new EpisodeFile { SeriesId = show.Id, SeasonNumber = 1, RelativePath = "2.mkv", QualityId = Qualities.Bluray1080.Id };
        db.EpisodeFiles.AddRange(low, good);
        await db.SaveChangesAsync(Ct);
        Episode Ep(int season, int number, string title, int age, int? file = null, bool monitored = true, int? series = null) => new()
        {
            SeriesId = series ?? show.Id, SeasonNumber = season, EpisodeNumber = number, Title = title, AirDate = today.AddDays(-age), EpisodeFileId = file, Monitored = monitored,
        };
        db.Episodes.AddRange(
            Ep(1, 1, "Secrets", 40, low.Id), Ep(1, 2, "Lies", 33, good.Id), Ep(1, 3, "Past", 26), Ep(1, 4, "Double", 19), Ep(1, 5, "Truths", 12, monitored: false),
            Ep(1, 6, "Tomorrow", -1), Ep(0, 1, "Special", 50), Ep(1, 1, "Unfollowed", 9, series: off.Id));
        await db.SaveChangesAsync(Ct);
        var past = db.Episodes.Local.Single(e => e.Title == "Past");
        db.Downloads.Add(new Download { InfoHash = "wanted-hash", Name = "Dark.S01E03", SavePath = "/dl", SeriesId = show.Id, EpisodeIds = [past.Id] });
        await db.SaveChangesAsync(Ct);
        return db.Episodes.Local.ToDictionary(e => e.Title!, e => e.Id);
    }

    private static string[] Titles(JsonElement page, string name = "title") =>
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty(name).GetString()!).ToArray();

    [Fact]
    public async Task Lists_missing_titles_and_files_below_the_cutoff()
    {
        await SeedAsync();
        var client = await factory.AdminClientAsync(Ct);
        Task<JsonElement> Get(string url) => client.GetFromJsonAsync<JsonElement>("/api/v1/wanted/" + url, Ct);

        // Monitored, out and without a file.
        var missing = await Get("missing?type=movies");
        Assert.Equal(["Alpha gone", "Zulu gone"], Titles(missing));
        Assert.Equal(["Zulu gone", "Alpha gone"], Titles(await Get("missing?type=movies&sort=title&desc=true")));
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("items")[0].GetProperty("quality").ValueKind);

        // Latest aired first, without specials, unaired or unmonitored episodes, or those of unmonitored series.
        var episodes = await Get("missing?type=episodes");
        Assert.Equal(["Double", "Past"], Titles(episodes, "episodeTitle"));
        Assert.Equal([false, true], episodes.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("downloading").GetBoolean()));
        Assert.Equal(["Past", "Double"], Titles(await Get("missing?type=episodes&sort=title"), "episodeTitle"));

        // Below the quality cutoff, or the score to upgrade until, unless the profile never upgrades.
        var cutoff = await Get("cutoff?type=movies");
        Assert.Equal(["Good, low score", "Low"], Titles(cutoff));
        Assert.Equal([true, false], cutoff.GetProperty("items").EnumerateArray().Select(m => m.GetProperty("scoreBelow").GetBoolean()));
        Assert.Equal("WEBDL-720p", cutoff.GetProperty("items")[1].GetProperty("quality").GetString());
        Assert.Equal("Bluray-1080p", cutoff.GetProperty("items")[1].GetProperty("cutoff").GetString());
        Assert.Equal(["Low", "Good, low score"], Titles(await Get("cutoff?type=movies&sort=quality")));
        Assert.Equal(["Secrets"], Titles(await Get("cutoff?type=episodes&sort=quality&desc=true"), "episodeTitle"));

        var counts = await Get("counts");
        Assert.Equal((2, 2), (counts.GetProperty("missing").GetProperty("movies").GetInt32(), counts.GetProperty("missing").GetProperty("episodes").GetInt32()));
        Assert.Equal((2, 1), (counts.GetProperty("cutoff").GetProperty("movies").GetInt32(), counts.GetProperty("cutoff").GetProperty("episodes").GetInt32()));

        // The dashboard's "missing" figures lead here, so they count the same.
        var library = (await client.GetFromJsonAsync<JsonElement>("/api/v1/dashboard", Ct)).GetProperty("library");
        Assert.Equal(2, library.GetProperty("movies").GetProperty("missing").GetInt32());
        Assert.Equal(2, library.GetProperty("episodes").GetProperty("missing").GetInt32());
    }

    [Fact]
    public async Task Searches_pages_and_checks_the_query()
    {
        await SeedAsync();
        var client = await factory.AdminClientAsync(Ct);
        Task<JsonElement> Get(string url) => client.GetFromJsonAsync<JsonElement>("/api/v1/wanted/" + url, Ct);

        var found = await Get("missing?type=movies&q=ZULU");
        Assert.Equal(["Zulu gone"], Titles(found));
        Assert.Equal((1, 2), (found.GetProperty("total").GetInt32(), found.GetProperty("libraryTotal").GetInt32()));
        Assert.Equal(["Past"], Titles(await Get("missing?type=episodes&q=past"), "episodeTitle"));
        Assert.Equal(2, Titles(await Get("missing?type=episodes&q=dark")).Length);
        Assert.Equal(["Zulu gone"], Titles(await Get("missing?type=movies&page=2&pageSize=1")));
        Assert.Equal(2, (await client.GetFromJsonAsync<int[]>("/api/v1/wanted/missing/ids?type=episodes&sort=date", Ct))!.Length);

        foreach (var bad in new[] { "missing", "missing?type=books", "cutoff?type=movies&sort=path", "missing/ids?type=episodes&sort=path" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/wanted/" + bad, Ct)).StatusCode);
    }

    [Fact]
    public async Task Search_covers_the_chosen_items_or_the_whole_list()
    {
        var episodes = await SeedAsync();
        var client = await factory.AdminClientAsync(Ct);
        async Task<string?> Search(string url, int[]? ids)
        {
            var res = await client.PostAsJsonAsync("/api/v1/wanted/" + url, new { ids }, Ct);
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
            return (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("name").GetString();
        }

        Assert.Equal("Search wanted: 2 movie(s)", await Search("missing/search?type=movies", null));
        Assert.Equal("Search wanted: 1 movie(s)", await Search("missing/search?type=movies&q=alpha", null));
        // Only what is still on the list: "Lies" has a good file by now.
        Assert.Equal("Search wanted: 1 episode(s)", await Search("missing/search?type=episodes", [episodes["Double"], episodes["Lies"]]));

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/v1/wanted/missing/search?type=episodes", new { ids = new[] { episodes["Lies"] } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/wanted/missing/search?type=movies", new { ids = Array.Empty<int>() }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Is_for_staff()
    {
        var admin = await factory.AdminClientAsync(Ct);
        var password = Guid.NewGuid().ToString();
        await admin.PostAsJsonAsync("/api/v1/users", new { username = "wendy", password, role = "User" }, Ct);
        var user = factory.CreateClient(new() { HandleCookies = true });
        (await user.PostAsJsonAsync("/api/v1/auth/login", new { username = "wendy", password }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/v1/wanted/missing?type=movies", Ct)).StatusCode);
    }
}

public sealed class WantedSqliteTests(KrakarrFactory factory) : WantedTests(factory), IClassFixture<KrakarrFactory>;

public sealed class WantedPostgresTests : WantedTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public WantedPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
