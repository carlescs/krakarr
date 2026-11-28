using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Krakarr.Host.Tests.Postgres;

/// <summary>
/// The model on a real PostgreSQL server: what the migrations create, and behaviour SQLite can't show (strict types,
/// constraints, collations). Each test starts from an empty database, reset by Respawn.
/// </summary>
public sealed class PostgresDatabaseTests(PostgresDatabase database) : IClassFixture<PostgresDatabase>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        database.SkipIfUnavailable();
        await database.ResetAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static User NewUser(string name) => new() { Username = name, PasswordHash = "hash", Role = UserRole.User };

    private static QualityProfile NewProfile() =>
        new() { Name = "HD", AllowedQualityIds = [Qualities.WebDl1080.Id, Qualities.Bluray1080.Id], CutoffQualityId = Qualities.Bluray1080.Id };

    [Fact]
    public async Task Migrations_are_applied_and_match_the_model()
    {
        await using var db = database.CreateContext();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        // A model change without its Postgres migration shows up here (SQLite has its own migrations).
        Assert.False(db.Database.HasPendingModelChanges(), "The model has changes the PostgreSQL migrations don't have; add a migration");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Every_test_starts_from_an_empty_database(int run)
    {
        await using var db = database.CreateContext();
        Assert.False(await db.Users.AnyAsync(Ct), $"run {run} found rows left by another test");

        var user = NewUser("user" + run);
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        // Identities restart too, so ids don't depend on which tests ran before.
        Assert.Equal(1, user.Id);
    }

    [Fact]
    public async Task Lower_case_search_folds_accented_letters_like_sqlite()
    {
        await using (var db = database.CreateContext())
        {
            var profile = NewProfile();
            db.QualityProfiles.Add(profile);
            await db.SaveChangesAsync(Ct);
            db.Movies.AddRange(
                new Movie { Title = "ÉLITE ÖSTERREICH", TmdbId = 1, Path = "/movies/a", QualityProfileId = profile.Id },
                new Movie { Title = "Other", TmdbId = 2, Path = "/movies/b", QualityProfileId = profile.Id });
            await db.SaveChangesAsync(Ct);
        }

        await using var read = database.CreateContext();
        var term = "élite österreich";
        var found = await read.Movies.AsNoTracking().Where(m => m.Title.ToLower().Contains(term)).Select(m => m.TmdbId).ToListAsync(Ct);
        Assert.Equal([1], found);
    }

    [Fact]
    public async Task Collections_and_json_columns_round_trip()
    {
        int movieId;
        await using (var db = database.CreateContext())
        {
            var format = new CustomFormat { Name = "Atmos", Specifications = [new() { Condition = CustomFormatCondition.Audio, Value = "Atmos" }] };
            db.CustomFormats.Add(format);
            await db.SaveChangesAsync(Ct);
            var profile = NewProfile();
            profile.FormatScores = [new(format.Id, 100)];
            db.QualityProfiles.Add(profile);
            await db.SaveChangesAsync(Ct);
            var movie = new Movie
            {
                Title = "Movie", TmdbId = 1, Path = "/movies/Movie", QualityProfileId = profile.Id, Languages = ["en", "es"],
                ReleaseDates = [new MovieReleaseDate("US", ReleaseDateType.Digital, new DateOnly(2020, 5, 1))],
                Added = new DateTimeOffset(2026, 1, 2, 8, 0, 0, 123, TimeSpan.Zero),
            };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(Ct);
            movieId = movie.Id;
        }

        await using var read = database.CreateContext();
        var stored = await read.Movies.AsNoTracking().Include(m => m.QualityProfile).SingleAsync(m => m.Id == movieId, Ct);
        Assert.Equal(["en", "es"], stored.Languages);
        Assert.Equal(new MovieReleaseDate("US", ReleaseDateType.Digital, new DateOnly(2020, 5, 1)), Assert.Single(stored.ReleaseDates));
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 8, 0, 0, 123, TimeSpan.Zero), stored.Added);
        Assert.Equal([Qualities.WebDl1080.Id, Qualities.Bluray1080.Id], stored.QualityProfile!.AllowedQualityIds);
        Assert.Equal(100, Assert.Single(stored.QualityProfile.FormatScores).Score);
        var spec = Assert.Single((await read.CustomFormats.AsNoTracking().SingleAsync(Ct)).Specifications);
        Assert.Equal(CustomFormatCondition.Audio, spec.Condition);
    }

    [Fact]
    public async Task Quality_profiles_in_use_cannot_be_deleted()
    {
        await using var db = database.CreateContext();
        var profile = NewProfile();
        db.QualityProfiles.Add(profile);
        await db.SaveChangesAsync(Ct);
        db.Movies.Add(new Movie { Title = "Movie", TmdbId = 1, Path = "/movies/Movie", QualityProfileId = profile.Id });
        await db.SaveChangesAsync(Ct);

        // ExecuteDelete skips EF's own checks, so this is the foreign key in the database refusing it.
        var ex = await Assert.ThrowsAsync<PostgresException>(() => db.QualityProfiles.Where(p => p.Id == profile.Id).ExecuteDeleteAsync(Ct));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, ex.SqlState);
    }

    [Fact]
    public async Task Deleting_a_user_removes_their_requests_and_keeps_the_ones_they_processed()
    {
        int processedId;
        await using (var db = database.CreateContext())
        {
            var admin = NewUser("admin");
            var user = NewUser("user");
            db.Users.AddRange(admin, user);
            await db.SaveChangesAsync(Ct);
            var processed = new MediaRequest { MediaType = MediaType.Movie, TmdbId = 1, Title = "Approved", RequestedById = user.Id, ProcessedById = admin.Id };
            var own = new MediaRequest { MediaType = MediaType.Movie, TmdbId = 2, Title = "Admin's own", RequestedById = admin.Id };
            db.MediaRequests.AddRange(processed, own);
            await db.SaveChangesAsync(Ct);
            processedId = processed.Id;
        }

        await using (var db = database.CreateContext())
        {
            // ExecuteDelete leaves the cascades to the database itself.
            Assert.Equal(1, await db.Users.Where(u => u.Username == "admin").ExecuteDeleteAsync(Ct));
        }

        await using var read = database.CreateContext();
        var left = await read.MediaRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(processedId, left.Id);
        Assert.Null(left.ProcessedById);
    }

    [Fact]
    public async Task Subscriptions_are_unique_per_title_while_nulls_stay_distinct()
    {
        await using var db = database.CreateContext();
        var user = NewUser("user");
        var profile = NewProfile();
        db.AddRange(user, profile);
        await db.SaveChangesAsync(Ct);
        var movie = new Movie { Title = "Movie", TmdbId = 1, Path = "/movies/Movie", QualityProfileId = profile.Id };
        var series = new Core.Domain.Series { Title = "Show", TmdbId = 2, Path = "/tv/Show", QualityProfileId = profile.Id };
        db.AddRange(movie, series);
        await db.SaveChangesAsync(Ct);

        // One movie and one series: each leaves the other column NULL, which doesn't clash.
        db.MediaSubscriptions.AddRange(
            new MediaSubscription { UserId = user.Id, MovieId = movie.Id },
            new MediaSubscription { UserId = user.Id, SeriesId = series.Id });
        await db.SaveChangesAsync(Ct);

        db.MediaSubscriptions.Add(new MediaSubscription { UserId = user.Id, MovieId = movie.Id });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }
}
