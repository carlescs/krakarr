using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Series;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>The RSS sync loads only the episodes of the seasons the feed names, including episodes scene-numbered into them.</summary>
public abstract class SeriesSeasonLoadTests
{
    private readonly KrakarrFactory _factory;

    protected SeriesSeasonLoadTests(KrakarrFactory factory) => _factory = factory;

    [Fact]
    public async Task Loads_the_episodes_of_the_named_seasons_and_their_scene_numbering()
    {
        var ct = TestContext.Current.CancellationToken;
        int seriesId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
            var series = new Krakarr.Core.Domain.Series { TmdbId = 9101, Title = "Season Loader", Year = 2020, Path = "/tv/season-loader", QualityProfileId = profile };
            series.Episodes.Add(new Episode { SeasonNumber = 1, EpisodeNumber = 1 });
            series.Episodes.Add(new Episode { SeasonNumber = 1, EpisodeNumber = 2 });
            // TheTVDB season 2 that scene releases still call season 1 (S01E03).
            series.Episodes.Add(new Episode { SeasonNumber = 2, EpisodeNumber = 1, SceneSeasonNumber = 1, SceneEpisodeNumber = 3 });
            series.Episodes.Add(new Episode { SeasonNumber = 3, EpisodeNumber = 1, AirDate = new DateOnly(2024, 3, 15) });
            db.Series.Add(series);
            await db.SaveChangesAsync(ct);
            seriesId = series.Id;
        }

        using var check = _factory.Services.CreateScope();
        var context = check.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var service = check.ServiceProvider.GetRequiredService<SeriesService>();
        var loaded = await service.LoadForSeasonsAsync(seriesId, [1], ct);
        Assert.NotNull(loaded);
        Assert.NotNull(loaded.QualityProfile);
        Assert.Equal(["1x1", "1x2", "2x1"], loaded.Episodes.Select(e => $"{e.SeasonNumber}x{e.EpisodeNumber}").Order());
        Assert.Equal(loaded.Episodes.Single(e => e.SeasonNumber == 2), SceneNumbering.Find(loaded.Episodes, 1, 3));

        // A daily show's releases name dates.
        context.ChangeTracker.Clear();
        var daily = await service.LoadForSeasonsAsync(seriesId, [], ct, airDates: [new DateOnly(2024, 3, 15)]);
        Assert.Equal(3, Assert.Single(daily!.Episodes).SeasonNumber);
    }
}

public sealed class SeriesSeasonLoadSqliteTests(KrakarrFactory factory) : SeriesSeasonLoadTests(factory), IClassFixture<KrakarrFactory>;

public sealed class SeriesSeasonLoadPostgresTests : SeriesSeasonLoadTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public SeriesSeasonLoadPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
