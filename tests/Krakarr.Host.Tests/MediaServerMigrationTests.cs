using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Database;
using Krakarr.MediaServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Krakarr.Host.Tests;

/// <summary>What was set up for Jellyfin, Emby and Plex by name still is once media servers are plugins.</summary>
public sealed class MediaServerMigrationTests(Postgres.PostgresServer postgres) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("krakarr-migration").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public Task Sqlite() => ConvertsAsync(DatabaseCopyTests.SqliteAt(Path.Combine(_dir, "krakarr.db")));

    [Fact]
    public async Task Postgres()
    {
        var connection = await postgres.CreateEmptyDatabaseAsync();
        Krakarr.Host.Tests.Postgres.PostgresServer.SkipUnless(connection is not null);
        try
        {
            await ConvertsAsync(new DatabaseTarget(DatabaseTarget.Postgres, connection!));
        }
        finally
        {
            await postgres.DropDatabaseAsync(connection!);
        }
    }

    private static async Task ConvertsAsync(DatabaseTarget target)
    {
        var ct = TestContext.Current.CancellationToken;
        string before;
        await using (var db = target.CreateContext())
        {
            var migrations = db.Database.GetMigrations().ToList();
            before = migrations[migrations.FindIndex(m => m.EndsWith("_MediaServerAccounts", StringComparison.Ordinal)) - 1];
            await db.GetService<IMigrator>().MigrateAsync(before, cancellationToken: ct);
            foreach (var (name, jellyfin, emby) in new (string, string?, string?)[] { ("anna", "j1", "e1"), ("bob", null, "e2"), ("zoe", null, null) })
            {
                await db.Database.ExecuteSqlAsync(
                    $"""INSERT INTO "Users" ("Username", "PasswordHash", "Role", "SecurityStamp", "CreatedAt", "JellyfinUserId", "EmbyUserId", "TotpLastStep", "PasswordSignInDisabled") VALUES ({name}, {"x"}, {3}, {"s"}, {DateTimeOffset.UnixEpoch}, {jellyfin}, {emby}, {0}, {false})""", ct);
            }

            await db.Database.MigrateAsync(ct);
        }

        await using (var db = target.CreateContext())
        {
            var users = await db.Users.OrderBy(u => u.Username).ToListAsync(ct);
            Assert.Equal(new Dictionary<string, string> { ["jellyfin"] = "j1", ["emby"] = "e1" }, users[0].MediaServerAccounts);
            Assert.Equal(new Dictionary<string, string> { ["emby"] = "e2" }, users[1].MediaServerAccounts);
            Assert.Empty(users[2].MediaServerAccounts);

            // A link changed in place is noticed, and links the older version doesn't know are dropped on the way back.
            users[2].MediaServerAccounts["kodi"] = "k";
            users[2].MediaServerAccounts["jellyfin"] = "j3";
            await db.SaveChangesAsync(ct);
            await ConvertsSettingsAsync(db, ct);
            await db.GetService<IMigrator>().MigrateAsync(before, cancellationToken: ct);
            Assert.Equal(["j1/e1", "/e2", "j3/"], await db.Database
                .SqlQuery<string>($"""SELECT COALESCE("JellyfinUserId", '') || '/' || COALESCE("EmbyUserId", '') AS "Value" FROM "Users" ORDER BY "Username" """).ToListAsync(ct));
        }
    }

    private static async Task ConvertsSettingsAsync(KrakarrDbContext db, CancellationToken ct)
    {
        var cache = new SettingsCache();
        await LegacyMediaServerSettings.ConvertAsync(db, cache, ct);
        Assert.False(await db.Settings.AnyAsync(s => s.Key == MediaServersSettings.SectionKey, ct)); // nothing to convert

        db.Settings.AddRange(
            new SettingEntry
            {
                Key = "jellyfin",
                Value = """{"url":"https://jf:8096 ","apiKey":"jk","publicUrl":"https://tv.example.com","refreshLibrary":false,"pathMappings":[{"from":"/data","to":"/media"}],"playStatusUserId":"u1"}""",
            },
            new SettingEntry { Key = "emby", Value = """{"url":null,"apiKey":null,"pathMappings":[],"playStatusUserId":null}""" },
            new SettingEntry { Key = "plex", Value = """{"url":"https://plex:32400","token":"pt","pathMappings":[],"playStatus":false}""" });
        await db.SaveChangesAsync(ct);
        await LegacyMediaServerSettings.ConvertAsync(db, cache, ct);

        var servers = (await new SettingsService(db, cache).GetAsync<MediaServersSettings>(ct)).Servers;
        Assert.Equal(["jellyfin", "plex"], servers.Keys.Order()); // one without an address wasn't in use
        var jellyfin = servers["jellyfin"];
        Assert.Equal(("https://jf:8096", "jk", "https://tv.example.com"), (jellyfin.Settings.Text("url"), jellyfin.Settings.Text("apiKey"), jellyfin.Settings.Text("publicUrl")));
        Assert.Equal((false, true, "u1"), (jellyfin.RefreshLibrary, jellyfin.PlayStatus, jellyfin.DefaultAccount));
        Assert.Equal([new PathMapping { From = "/data", To = "/media" }], jellyfin.PathMappings);
        Assert.Equal(("pt", true, false, null), (servers["plex"].Settings.Text("token"), servers["plex"].RefreshLibrary, servers["plex"].PlayStatus, servers["plex"].DefaultAccount));
        Assert.Equal([MediaServersSettings.SectionKey], await db.Settings.Select(s => s.Key).ToListAsync(ct));

        // A restored backup of an older version brings back the rows it had; servers it doesn't have stay.
        db.Settings.Add(new SettingEntry { Key = "plex", Value = JsonSerializer.Serialize(new { url = "https://old-plex", token = "old", playStatus = true }) });
        await db.SaveChangesAsync(ct);
        await LegacyMediaServerSettings.ConvertAsync(db, cache, ct);
        servers = (await new SettingsService(db, cache).GetAsync<MediaServersSettings>(ct)).Servers;
        Assert.Equal(("old", true, "jk"), (servers["plex"].Settings.Text("token"), servers["plex"].PlayStatus, servers["jellyfin"].Settings.Text("apiKey")));
    }
}
