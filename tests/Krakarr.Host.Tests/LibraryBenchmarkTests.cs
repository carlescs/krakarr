using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Series;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>
/// Opt-in timings for the library-wide queries against a large seeded library (300 series × 100 episodes, 2,000 movies).
/// Skipped unless <c>KRAKARR_BENCHMARK=1</c>; run with
/// <c>KRAKARR_BENCHMARK=1 dotnet test --project tests/Krakarr.Host.Tests -p:SkipWebBuild=true -- --filter-class *LibraryBenchmarkTests --output Detailed</c>.
/// </summary>
public sealed class LibraryBenchmarkTests
{
    private const int SeriesCount = 300, SeasonsPerSeries = 10, EpisodesPerSeason = 10, MovieCount = 2_000, Iterations = 10;

    [Fact]
    public async Task Times_library_queries_on_a_large_library()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("KRAKARR_BENCHMARK") == "1", "Set KRAKARR_BENCHMARK=1 to run the library benchmark.");
        var ct = TestContext.Current.CancellationToken;
        using var factory = new KrakarrFactory();
        var seeding = Stopwatch.StartNew();
        await SeedAsync(factory.Services, ct);
        Log($"Seeded {SeriesCount} series × {SeasonsPerSeries * EpisodesPerSeason} episodes and {MovieCount} movies in {seeding.ElapsedMilliseconds} ms");

        var client = factory.CreateClient(new() { HandleCookies = true });
        (await client.PostAsJsonAsync("/api/v1/auth/setup", new { username = "admin", password = "correct-horse", setupToken = KrakarrFactory.TestSetupToken }, ct))
            .EnsureSuccessStatusCode();

        async Task Http(string label, string url)
        {
            await Time(label, async () => (await client.GetAsync(url, ct)).EnsureSuccessStatusCode());
        }

        await Http("GET /series (title)", "/api/v1/series?pageSize=60");
        await Http("GET /series (episodes)", "/api/v1/series?pageSize=60&sort=episodes");
        await Http("GET /series (next airing)", "/api/v1/series?pageSize=60&sort=nextAiring");
        await Http("GET /series/ids", "/api/v1/series/ids");
        await Http("GET /movies", "/api/v1/movies?pageSize=60");
        await Http("GET /subtitles/wanted (page 1)", "/api/v1/subtitles/wanted?pageSize=60");
        await Http("GET /subtitles/wanted (page 100)", "/api/v1/subtitles/wanted?pageSize=60&page=100");
        await Http("GET /subtitles/wanted/counts", "/api/v1/subtitles/wanted/counts");

        // What the RSS sync loads for one series with candidates: the whole series vs only the seasons the feed names.
        var seriesId = await QueryAsync(factory.Services, db => db.Series.Select(s => s.Id).FirstAsync(ct));
        int full = 0, slim = 0;
        await Time("RSS: load series with all episodes", () => Scoped(factory.Services, async sp =>
            full = (await sp.GetRequiredService<SeriesService>().LoadAsync(seriesId, ct))!.Episodes.Count));
        await Time("RSS: load series with one season", () => Scoped(factory.Services, async sp =>
            slim = (await sp.GetRequiredService<SeriesService>().LoadForSeasonsAsync(seriesId, [3], ct))!.Episodes.Count));
        Log($"RSS episodes loaded per series: {full} → {slim}");
        Assert.Equal(EpisodesPerSeason, slim);
    }

    private static async Task Time(string label, Func<Task> action)
    {
        await action(); // warm-up (query compilation, caches)
        var samples = new List<double>(Iterations);
        for (var i = 0; i < Iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            await action();
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        Log($"{label,-40} median {samples[Iterations / 2],8:F1} ms   min {samples[0],8:F1} ms");
    }

    private static void Log(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
    }

    private static async Task Scoped(IServiceProvider services, Func<IServiceProvider, Task> action)
    {
        using var scope = services.CreateScope();
        await action(scope.ServiceProvider);
    }

    private static async Task<T> QueryAsync<T>(IServiceProvider services, Func<KrakarrDbContext, Task<T>> query)
    {
        using var scope = services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>());
    }

    private static async Task SeedAsync(IServiceProvider services, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(new SubtitleSettings { Enabled = true, Languages = ["en", "es"] }, ct);
        var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var random = new Random(42);

        for (var s = 0; s < SeriesCount; s++)
        {
            await SeedSeriesAsync(db, s, profile, today, random, ct);
        }

        await SeedMoviesAsync(db, profile, ct);
    }

    /// <summary>One series with its episodes, most aired ones downloaded and some of those with a subtitle on disk.</summary>
    private static async Task SeedSeriesAsync(KrakarrDbContext db, int s, int profile, DateOnly today, Random random, CancellationToken ct)
    {
        var series = new Krakarr.Core.Domain.Series
        {
            TmdbId = 100_000 + s, Title = $"Benchmark Show {s:000}", SortTitle = $"benchmark show {s:000}", Year = 2000 + s % 25,
            Path = $"/tv/show-{s:000}", QualityProfileId = profile, Monitored = s % 4 != 0,
        };
        for (var season = 1; season <= SeasonsPerSeries; season++)
        {
            series.Seasons.Add(new Season { SeasonNumber = season, Monitored = true });
            for (var e = 1; e <= EpisodesPerSeason; e++)
            {
                var airDate = today.AddDays(-((SeasonsPerSeries - season) * 365) - (EpisodesPerSeason - e) * 7 + random.Next(-3, 60));
                var episode = new Episode { SeasonNumber = season, EpisodeNumber = e, AirDate = airDate, Title = $"Episode {e}", Monitored = true };
                series.Episodes.Add(episode);
            }
        }

        db.Series.Add(series);
        await db.SaveChangesAsync(ct);
        foreach (var episode in series.Episodes.Where(e => e.AirDate < today && random.NextDouble() < 0.8))
        {
            episode.EpisodeFile = new EpisodeFile
            {
                SeriesId = series.Id, SeasonNumber = episode.SeasonNumber, Size = 1_500_000_000,
                RelativePath = $"Season {episode.SeasonNumber}/S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}.mkv",
                QualityId = Qualities.WebDl1080.Id, EmbeddedSubtitles = random.NextDouble() < 0.3 ? "en" : null,
            };
        }

        await db.SaveChangesAsync(ct);
        foreach (var file in series.Episodes.Where(e => e.EpisodeFile is not null && random.NextDouble() < 0.4).Select(e => e.EpisodeFile!))
        {
            db.SubtitleFiles.Add(new SubtitleFile { EpisodeFileId = file.Id, Language = "en", Path = $"{series.Path}/{file.RelativePath}.en.srt", Provider = "disk" });
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private static async Task SeedMoviesAsync(KrakarrDbContext db, int profile, CancellationToken ct)
    {
        var batch = new List<Movie>(200);
        for (var m = 0; m < MovieCount; m++)
        {
            var movie = new Movie
            {
                TmdbId = 500_000 + m, Title = $"Benchmark Movie {m:0000}", SortTitle = $"benchmark movie {m:0000}", Year = 1980 + m % 45,
                Path = $"/movies/movie-{m:0000}", QualityProfileId = profile, Monitored = true,
            };
            db.Movies.Add(movie);
            batch.Add(movie);
            if (batch.Count < 200 && m < MovieCount - 1) continue;

            await db.SaveChangesAsync(ct);
            foreach (var owned in batch.Where(x => x.TmdbId % 10 < 7))
                owned.MovieFile = new MovieFile { MovieId = owned.Id, RelativePath = $"{owned.Title}.mkv", Size = 8_000_000_000, QualityId = Qualities.Bluray1080.Id };
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            batch.Clear();
        }
    }
}
