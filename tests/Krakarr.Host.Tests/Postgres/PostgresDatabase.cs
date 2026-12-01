using Krakarr.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Krakarr.Data;
using Krakarr.Host.Database;
using Npgsql;
using Respawn;
using Respawn.Graph;

namespace Krakarr.Host.Tests.Postgres;

/// <summary>
/// A migrated PostgreSQL database shared by the tests of one class, emptied by Respawn before each test
/// (<see cref="ResetAsync"/>): every table but the migration history is cleared and identities restart at 1.
/// </summary>
public sealed class PostgresDatabase(PostgresServer server) : IAsyncLifetime
{
    private Respawner? _respawner;

    private DatabaseTarget? _target;

    public DatabaseTarget Target => _target ?? throw new InvalidOperationException("No PostgreSQL server; call SkipIfUnavailable first");

    public KrakarrDbContext CreateContext() => Target.CreateContext();

    public void SkipIfUnavailable() => PostgresServer.SkipUnless(_target is not null);

    public async ValueTask InitializeAsync()
    {
        if (await server.CreateMigratedDatabaseAsync() is not { } connectionString) return;
        _target = new DatabaseTarget(DatabaseTarget.Postgres, connectionString);
        await using var connection = new NpgsqlConnection(Target.ConnectionString);
        await connection.OpenAsync();
        _respawner = await Respawner.CreateAsync(connection, new RespawnerOptions
        {
            DbAdapter = DbAdapter.Postgres,
            SchemasToInclude = ["public"],
            TablesToIgnore = [new Table("public", "__EFMigrationsHistory")],
            WithReseed = true,
        });
    }

    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(Target.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await _respawner!.ResetAsync(connection);
        await RestoreSeedDataAsync();
    }

    /// <summary>
    /// Puts back the rows the migrations seed (the built-in libraries, which titles and root folders use by default).
    /// Respawn truncates with CASCADE, which also empties tables that reference a truncated one, ignored or not.
    /// </summary>
    private async Task RestoreSeedDataAsync()
    {
        await using var db = CreateContext();
        var seeds = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Library))!.GetSeedData();
        foreach (var row in seeds)
        {
            var library = new Library { Name = (string)row[nameof(Library.Name)]! };
            db.Entry(library).CurrentValues.SetValues(row);
            db.Libraries.Add(library);
        }

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        // Explicit ids don't move the identity, which Respawn restarted at 1.
        await db.Database.ExecuteSqlRawAsync(
            """SELECT setval(pg_get_serial_sequence('"Libraries"', 'Id'), (SELECT MAX("Id") FROM "Libraries"))""", TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_target is not null) await server.DropDatabaseAsync(_target.ConnectionString);
    }
}
