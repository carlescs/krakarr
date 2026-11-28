using DotNet.Testcontainers.Builders;
using Krakarr.Host.Database;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Krakarr.Host.Tests.Postgres.PostgresServer))]

namespace Krakarr.Host.Tests.Postgres;

/// <summary>
/// One PostgreSQL server for the whole test run: a Testcontainers container, started the first time a test asks for
/// it, or the server in <c>KRAKARR_TEST_POSTGRES</c> (a connection string for a user that may create databases) when
/// that is set. Every test gets databases of its own, cloned from a template that is migrated once.
/// </summary>
/// <remarks>
/// Without Docker the PostgreSQL tests are skipped, except on CI (<c>CI</c> set), where they fail so they can't
/// silently stop running.
/// </remarks>
public sealed class PostgresServer : IAsyncDisposable
{
    public const string ServerVariable = "KRAKARR_TEST_POSTGRES";

    // Named per run, so runs sharing a KRAKARR_TEST_POSTGRES server don't drop each other's template.
    private readonly string _template = "krakarr_template_" + Guid.NewGuid().ToString("N")[..12];

    private static readonly bool OnCi = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));

    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _cloneLock = new(1, 1);
    private PostgreSqlContainer? _container;
    private Task<string?>? _start;

    /// <summary>
    /// Skips the current test when there is no server. Fixtures can't skip (xUnit reports that as a failure), so they
    /// leave their database unset and the test calls this from its constructor or InitializeAsync.
    /// </summary>
    public static void SkipUnless(bool available)
    {
        if (!available) Assert.Skip($"PostgreSQL tests need Docker (or {ServerVariable} pointing at a server)");
    }

    /// <summary>The server's connection string (to its maintenance database), or null when no server is available.</summary>
    public async Task<string?> ConnectionStringAsync()
    {
        await _startLock.WaitAsync();
        try
        {
            _start ??= StartAsync();
        }
        finally
        {
            _startLock.Release();
        }

        return await _start;
    }

    /// <summary>A new, empty database on the server, or null when no server is available.</summary>
    public Task<string?> CreateEmptyDatabaseAsync() => CreateDatabaseAsync(template: null);

    /// <summary>A new database with every migration applied (cloned from the template, so it takes milliseconds), or null.</summary>
    public Task<string?> CreateMigratedDatabaseAsync() => CreateDatabaseAsync(_template);

    /// <summary>Drops a database made by this server, closing any connection still open on it.</summary>
    public async Task DropDatabaseAsync(string connectionString)
    {
        var name = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        NpgsqlConnection.ClearAllPools();
        if (await ConnectionStringAsync() is { } server) await ExecuteAsync(server, $"""DROP DATABASE IF EXISTS "{name}" WITH (FORCE)""");
    }

    private async Task<string?> CreateDatabaseAsync(string? template)
    {
        if (await ConnectionStringAsync() is not { } server) return null;
        var name = "krakarr_test_" + Guid.NewGuid().ToString("N")[..12];
        // CREATE DATABASE ... TEMPLATE fails while another session uses the template, so clones are made one at a time.
        await _cloneLock.WaitAsync();
        try
        {
            await ExecuteAsync(server, template is null ? $"""CREATE DATABASE "{name}" """ : $"""CREATE DATABASE "{name}" TEMPLATE "{template}" """);
        }
        finally
        {
            _cloneLock.Release();
        }

        return For(server, name);
    }

    private async Task<string?> StartAsync()
    {
        var server = Environment.GetEnvironmentVariable(ServerVariable) is { Length: > 0 } configured
            ? configured
            : await StartContainerAsync();
        if (server is null) return null;

        // Migrations run once, into the template every test database is cloned from.
        await ExecuteAsync(server, $"""CREATE DATABASE "{_template}" """);
        var template = For(server, _template);
        await using (var db = new DatabaseTarget(DatabaseTarget.Postgres, template).CreateContext())
        {
            await db.Database.MigrateAsync();
        }

        // No connection may stay open on a template while it is cloned.
        await using (var connection = new NpgsqlConnection(template))
        {
            NpgsqlConnection.ClearPool(connection);
        }

        return server;
    }

    private async Task<string?> StartContainerAsync()
    {
        try
        {
            // fsync off: the data is thrown away, so durability only costs time.
            var container = new PostgreSqlBuilder("postgres:17-alpine")
                .WithCommand("-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off")
                .Build();
            await container.StartAsync();
            _container = container;
            return container.GetConnectionString();
        }
        catch (Exception ex) when (!OnCi && ex is DockerUnavailableException or ArgumentException or InvalidOperationException)
        {
            // No Docker here (Testcontainers fails to find an endpoint before it starts anything).
            return null;
        }
    }

    private static string For(string server, string database) =>
        new NpgsqlConnectionStringBuilder(server) { Database = database, Pooling = true }.ConnectionString;

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
        else if (_start is { IsCompletedSuccessfully: true, Result: { } server })
        {
            // An external server outlives the run: leave it as it was.
            await ExecuteAsync(server, $"""DROP DATABASE IF EXISTS "{_template}" WITH (FORCE)""");
        }

        _startLock.Dispose();
        _cloneLock.Dispose();
    }
}
