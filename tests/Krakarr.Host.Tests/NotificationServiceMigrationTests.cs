using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Host.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Krakarr.Host.Tests;

/// <summary>Agents stored with a number for their service keep working once services go by name, and back.</summary>
public sealed class NotificationServiceMigrationTests(Postgres.PostgresServer postgres) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("krakarr-migration").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public Task Sqlite() => ConvertsAgentsAsync(DatabaseCopyTests.SqliteAt(Path.Combine(_dir, "krakarr.db")));

    [Fact]
    public async Task Postgres()
    {
        var connection = await postgres.CreateEmptyDatabaseAsync();
        Krakarr.Host.Tests.Postgres.PostgresServer.SkipUnless(connection is not null);
        try
        {
            await ConvertsAgentsAsync(new DatabaseTarget(DatabaseTarget.Postgres, connection!));
        }
        finally
        {
            await postgres.DropDatabaseAsync(connection!);
        }
    }

    private static async Task ConvertsAgentsAsync(DatabaseTarget target)
    {
        var ct = TestContext.Current.CancellationToken;
        string before;
        await using (var db = target.CreateContext())
        {
            var migrations = db.Database.GetMigrations().ToList();
            before = migrations[migrations.FindIndex(m => m.EndsWith("_NotificationServiceNames", StringComparison.Ordinal)) - 1];
            await db.GetService<IMigrator>().MigrateAsync(before, cancellationToken: ct);

            // As the version before wrote them, with null for what a service doesn't have.
            (int Type, string Settings)[] old =
            [
                (0, """{"url":"https://example.com/hook","token":null,"chatId":null,"topic":null}"""),
                (1, """{"url":null,"token":"https://discord.com/api/webhooks/1/x","chatId":null,"topic":null}"""),
                (2, """{"url":null,"token":"1:a","chatId":"-100","topic":null}"""),
                (3, """{"url":"https://ntfy.sh","token":null,"chatId":null,"topic":"krakarr"}"""),
                (4, """{"url":"https://gotify.example.com","token":"app","chatId":null,"topic":null}"""),
            ];
            foreach (var (type, settings) in old)
            {
                await db.Database.ExecuteSqlAsync(
                    $"""INSERT INTO "NotificationAgents" ("Name", "Type", "Enabled", "Events", "Settings") VALUES ({"Agent " + type}, {type}, {true}, {31}, {settings})""", ct);
            }

            await db.Database.MigrateAsync(ct);
        }

        await using (var db = target.CreateContext())
        {
            var agents = await db.NotificationAgents.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct);
            Assert.Equal(["webhook", "discord", "telegram", "ntfy", "gotify"], agents.Select(a => a.Type));
            Assert.All(agents, a => Assert.Equal((true, NotificationEvents.All), (a.Enabled, a.Events)));
            Assert.Equal("https://example.com/hook", agents[0].Settings.Text("url"));
            Assert.False(agents[0].Settings.Has("token"));
            Assert.Equal("https://discord.com/api/webhooks/1/x", agents[1].Settings.Text("token"));
            Assert.Equal("-100", agents[2].Settings.Text("chatId"));
            Assert.Equal("krakarr", agents[3].Settings.Text("topic"));

            // Going back drops what the older version has no number for.
            db.NotificationAgents.Add(new NotificationAgent { Name = "New", Type = "email", Settings = new PluginValues() });
            await db.SaveChangesAsync(ct);
            await db.GetService<IMigrator>().MigrateAsync(before, cancellationToken: ct);
            Assert.Equal([0, 1, 2, 3, 4], await db.Database.SqlQuery<int>($"""SELECT "Type" AS "Value" FROM "NotificationAgents" ORDER BY "Name" """).ToListAsync(ct));
        }
    }
}
