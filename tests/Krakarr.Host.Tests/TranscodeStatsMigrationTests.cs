using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Krakarr.Host.Tests;

/// <summary>The migration that adds the stored re-encoding statistics counts the jobs already in the history.</summary>
public sealed class TranscodeStatsMigrationTests(Postgres.PostgresServer postgres) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("krakarr-migration").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public Task Sqlite() => BackfillsHistoryAsync(DatabaseCopyTests.SqliteAt(Path.Combine(_dir, "krakarr.db")));

    [Fact]
    public async Task Postgres()
    {
        var connection = await postgres.CreateEmptyDatabaseAsync();
        Krakarr.Host.Tests.Postgres.PostgresServer.SkipUnless(connection is not null);
        try
        {
            await BackfillsHistoryAsync(new DatabaseTarget(DatabaseTarget.Postgres, connection!));
        }
        finally
        {
            await postgres.DropDatabaseAsync(connection!);
        }
    }

    private static async Task BackfillsHistoryAsync(DatabaseTarget target)
    {
        var ct = TestContext.Current.CancellationToken;
        var finished = new DateTimeOffset(2026, 3, 1, 10, 45, 0, TimeSpan.Zero);
        var failed = new DateTimeOffset(2026, 3, 2, 0, 10, 0, TimeSpan.Zero);
        await using (var db = target.CreateContext())
        {
            var migrations = db.Database.GetMigrations().ToList();
            var stats = migrations.FindIndex(m => m.EndsWith("_TranscodeStatistics", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(migrations[stats - 1], cancellationToken: ct);

            // Plain SQL with the columns of that time: the current model may have more.
            var binary = new DateTimeOffsetToBinaryConverter();
            var sqlite = db.Database.IsSqlite();
            object? When(DateTimeOffset? at) => at is not { } value ? null : sqlite ? binary.ConvertToProvider(value) : value;
            Task Job(TranscodeJobStatus status, long source, long? output, DateTimeOffset? end, bool started = true)
            {
                object?[] values =
                [
                    "Old", "/data/movies/Old/a.mkv", (int)status, (int)TranscodeTrigger.Scan, "libx265", false, "AVC", "HEVC", "To HEVC", 0L, source,
                    output, 100.0, 400.0, When(finished.AddHours(-2)), When(started ? finished.AddHours(-1) : null), When(end),
                ];
                // Raw SQL can't take null parameters: missing values are written as NULL.
                var placeholders = string.Join(", ", values.Select((v, i) => v is null ? "NULL" : $"{{{i}}}"));
                var sql = """
                    INSERT INTO "TranscodeJobs" ("Title", "SourcePath", "Status", "Trigger", "Encoder", "Hardware", "SourceCodec", "TargetCodec",
                        "RuleName", "Position", "SourceSize", "OutputSize", "EncodeSeconds", "DurationSeconds", "Queued", "Started", "Finished")
                    """ + $" VALUES ({placeholders})";
                return db.Database.ExecuteSqlRawAsync(sql, values.Select(v => v ?? 0), ct);
            }

            await Job(TranscodeJobStatus.Succeeded, 1000, 400, finished);
            await Job(TranscodeJobStatus.Succeeded, 2000, 1500, finished.AddMinutes(10));
            await Job(TranscodeJobStatus.Failed, 3000, null, failed);
            await Job(TranscodeJobStatus.Cancelled, 4000, null, finished, started: false);
            await Job(TranscodeJobStatus.Queued, 5000, null, null, started: false);
            await db.Database.MigrateAsync(ct);
        }

        await using (var db = target.CreateContext())
        {
            var rows = await db.TranscodeStats.AsNoTracking().OrderBy(s => s.Hour).ToListAsync(ct);
            Assert.Equal(2, rows.Count);
            var done = rows[0];
            Assert.Equal(TranscodeStat.HourOf(finished), done.Hour);
            Assert.Equal((TranscodeJobStatus.Succeeded, TranscodeTrigger.Scan, "libx265", "To HEVC"), (done.Status, done.Trigger, done.Encoder, done.RuleName));
            Assert.Equal(2, done.Count);
            Assert.Equal(3000, done.SourceBytes);
            Assert.Equal(1900, done.OutputBytes);
            Assert.Equal(600, done.MaxSavedBytes);
            Assert.Equal(200, done.EncodeSeconds);
            Assert.Equal(800, done.MediaSeconds);
            Assert.Equal(7200, done.WaitSeconds, 1);
            Assert.Null(done.LibraryId);

            Assert.Equal(TranscodeStat.HourOf(failed), rows[1].Hour);
            Assert.Equal((TranscodeJobStatus.Failed, 1, 0L), (rows[1].Status, rows[1].Count, rows[1].SourceBytes));
        }
    }
}
