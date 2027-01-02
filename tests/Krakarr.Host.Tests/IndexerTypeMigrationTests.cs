using Krakarr.Core.Domain;
using Krakarr.Host.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Krakarr.Host.Tests;

/// <summary>Indexers stored with an address and key of their own keep them once those are their type's settings, and back.</summary>
public sealed class IndexerTypeMigrationTests(Postgres.PostgresServer postgres) : IDisposable
{
    private sealed record OldRow(string Name, int Protocol, string BaseUrl, string ApiPath, string? ApiKey);

    private readonly string _dir = Directory.CreateTempSubdirectory("krakarr-migration").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public Task Sqlite() => ConvertsIndexersAsync(DatabaseCopyTests.SqliteAt(Path.Combine(_dir, "krakarr.db")));

    [Fact]
    public async Task Postgres()
    {
        var connection = await postgres.CreateEmptyDatabaseAsync();
        Krakarr.Host.Tests.Postgres.PostgresServer.SkipUnless(connection is not null);
        try
        {
            await ConvertsIndexersAsync(new DatabaseTarget(DatabaseTarget.Postgres, connection!));
        }
        finally
        {
            await postgres.DropDatabaseAsync(connection!);
        }
    }

    private static async Task ConvertsIndexersAsync(DatabaseTarget target)
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Guid.NewGuid().ToString("N") + "\"é\\";
        OldRow[] old =
        [
            new("A", 1, "https://a.example.com/torznab", "/api", key),
            new("B", 2, "https://b.example.com/api", "", null),
            new("C", 1, "https://c.example.com", "/v2/api", null),
        ];
        string before;
        await using (var db = target.CreateContext())
        {
            var migrations = db.Database.GetMigrations().ToList();
            before = migrations[migrations.FindIndex(m => m.EndsWith("_IndexerTypes", StringComparison.Ordinal)) - 1];
            await db.GetService<IMigrator>().MigrateAsync(before, cancellationToken: ct);
            var sqlite = db.Database.ProviderName == Krakarr.Data.KrakarrDbContext.SqliteProviderName;
            object categories = sqlite ? "[2040]" : new[] { 2040 };
            object added = sqlite ? 0L : DateTimeOffset.UnixEpoch;
            foreach (var row in old)
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "Indexers" ("Name", "Protocol", "BaseUrl", "ApiPath", "ApiKey", "MovieCategories", "TvCategories", "Enabled", "EnableRss", "Priority", "MinimumSeeders", "SeedRatio", "Added")
                    VALUES ({row.Name}, {row.Protocol}, {row.BaseUrl}, {row.ApiPath}, {row.ApiKey}, {categories}, {categories}, {true}, {false}, {7}, {2}, {1.5}, {added})
                    """, ct);
            }

            await db.Database.MigrateAsync(ct);
        }

        await using (var db = target.CreateContext())
        {
            var indexers = await db.Indexers.AsNoTracking().OrderBy(i => i.Name).ToListAsync(ct);
            Assert.Equal(["torznab", "newznab", "torznab"], indexers.Select(i => i.Type));
            Assert.Equal(old.Select(r => r.BaseUrl), indexers.Select(i => i.Settings.Text("url")));
            Assert.Equal(["/api", "/", "/v2/api"], indexers.Select(i => i.Settings.Text("apiPath")));
            Assert.Equal([key, null, null], indexers.Select(i => i.Settings.Text("apiKey")));
            Assert.All(indexers, i => Assert.Equal((true, false, 7, 2, 1.5, 2040), (i.Enabled, i.EnableRss, i.Priority, i.MinimumSeeders, i.SeedRatio, Assert.Single(i.MovieCategories))));

            // Going back drops what the older version can't search.
            db.Indexers.Add(new Indexer { Name = "New", Type = "tracker" });
            await db.SaveChangesAsync(ct);
            await db.GetService<IMigrator>().MigrateAsync(before, cancellationToken: ct);
            Assert.Equal(old, await db.Database.SqlQuery<OldRow>($"""SELECT "Name", "Protocol", "BaseUrl", "ApiPath", "ApiKey" FROM "Indexers" ORDER BY "Name" """).ToListAsync(ct));
        }
    }
}
