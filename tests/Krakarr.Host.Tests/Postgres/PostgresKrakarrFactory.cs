using Microsoft.AspNetCore.Hosting;

namespace Krakarr.Host.Tests.Postgres;

/// <summary><see cref="KrakarrFactory"/> on a PostgreSQL database of its own, already migrated, instead of SQLite.</summary>
public class PostgresKrakarrFactory(PostgresServer server) : KrakarrFactory, IAsyncLifetime
{
    private string? _connectionString;

    public void SkipIfUnavailable() => PostgresServer.SkipUnless(_connectionString is not null);

    public async ValueTask InitializeAsync() => _connectionString = await server.CreateMigratedDatabaseAsync();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Database:Provider", "postgres");
        builder.UseSetting("Database:ConnectionString", _connectionString
            ?? throw new InvalidOperationException("No PostgreSQL server; call SkipIfUnavailable first"));
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_connectionString is not null) await server.DropDatabaseAsync(_connectionString);
    }
}
