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
    }

    public async ValueTask DisposeAsync()
    {
        if (_target is not null) await server.DropDatabaseAsync(_target.ConnectionString);
    }
}
