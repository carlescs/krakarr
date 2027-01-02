using System.Data.Common;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Krakarr.Downloads.Tests;

public class SettingsServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs something once, between a query and the use of its result.</summary>
    private sealed class AfterQuery(Func<Task> action) : DbCommandInterceptor
    {
        private bool _done;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await action();
            }

            return result;
        }
    }

    [Fact]
    public async Task A_save_during_the_first_read_is_not_overwritten_in_the_cache()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        var options = new DbContextOptionsBuilder<KrakarrDbContext>().UseSqlite(connection).Options;
        var cache = new SettingsCache();
        await using var writer = new KrakarrDbContext(options);
        await writer.Database.EnsureCreatedAsync(Ct);
        var save = new AfterQuery(() => new SettingsService(writer, cache).SaveAsync(new DownloadClientSettings { Direct = new() { MaxDownloadRateKiB = 1024 } }, Ct));
        await using var reader = new KrakarrDbContext(new DbContextOptionsBuilder<KrakarrDbContext>(options).AddInterceptors(save).Options);

        var read = await new SettingsService(reader, cache).GetAsync<DownloadClientSettings>(Ct);

        Assert.Equal(1024, read.Direct?.MaxDownloadRateKiB);
        Assert.Equal(1024, (await new SettingsService(reader, cache).GetAsync<DownloadClientSettings>(Ct)).Direct?.MaxDownloadRateKiB);
    }
}
