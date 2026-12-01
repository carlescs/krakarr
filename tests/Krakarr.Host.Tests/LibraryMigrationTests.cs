using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Krakarr.Host.Tests;

/// <summary>The migration that adds libraries puts existing root folders into the built-in library of their type.</summary>
public sealed class LibraryMigrationTests(Postgres.PostgresServer postgres) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("krakarr-migration").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public Task Sqlite() => MigratesExistingRootFoldersAsync(DatabaseCopyTests.SqliteAt(Path.Combine(_dir, "krakarr.db")));

    [Fact]
    public async Task Postgres()
    {
        var connection = await postgres.CreateEmptyDatabaseAsync();
        Krakarr.Host.Tests.Postgres.PostgresServer.SkipUnless(connection is not null);
        try
        {
            await MigratesExistingRootFoldersAsync(new DatabaseTarget(DatabaseTarget.Postgres, connection!));
        }
        finally
        {
            await postgres.DropDatabaseAsync(connection!);
        }
    }

    private static async Task MigratesExistingRootFoldersAsync(DatabaseTarget target)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = target.CreateContext())
        {
            var migrations = db.Database.GetMigrations().ToList();
            var libraries = migrations.FindIndex(m => m.EndsWith("_Libraries", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(migrations[libraries - 1], cancellationToken: ct);
            await db.Database.ExecuteSqlRawAsync(
                """INSERT INTO "RootFolders" ("Path", "MediaType") VALUES ('/data/movies', 1), ('/data/tv', 2)""", ct);
            await db.Database.MigrateAsync(ct);
        }

        await using (var db = target.CreateContext())
        {
            var folders = await db.RootFolders.AsNoTracking().OrderBy(r => r.Path).Select(r => new { r.Path, r.LibraryId }).ToListAsync(ct);
            Assert.Equal([("/data/movies", Library.SeededMovies), ("/data/tv", Library.SeededSeries)], folders.Select(f => (f.Path, f.LibraryId)));
            Assert.Equal(["Movies", "Series"], await db.Libraries.OrderBy(l => l.Id).Select(l => l.Name).ToListAsync(ct));

            // New libraries get fresh ids after the seeded ones (PostgreSQL's identity was moved past them).
            var anime = new Library { Name = "Anime", MediaType = MediaType.Series, Icon = "torii", DefaultNumbering = EpisodeNumbering.Absolute, SearchCategories = [5070] };
            db.Libraries.Add(anime);
            await db.SaveChangesAsync(ct);
            Assert.Equal(3, anime.Id);
        }
    }
}
