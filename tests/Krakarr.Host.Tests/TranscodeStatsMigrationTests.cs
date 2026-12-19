using System.Data;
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
            await db.Database.OpenConnectionAsync(ct);
            var connection = db.Database.GetDbConnection();
            (object Value, DbType Type) When(DateTimeOffset? at)
            {
                if (at is not { } value) return (DBNull.Value, sqlite ? DbType.Int64 : DbType.DateTimeOffset);
                return sqlite ? (binary.ConvertToProvider(value)!, DbType.Int64) : (value, DbType.DateTimeOffset);
            }
            async Task Job(TranscodeJobStatus status, long source, long? output, DateTimeOffset? end, bool started = true)
            {
                (object Value, DbType Type)[] values =
                [
                    ("Old", DbType.String), ("/data/movies/Old/a.mkv", DbType.String), ((int)status, DbType.Int32), ((int)TranscodeTrigger.Scan, DbType.Int32),
                    ("libx265", DbType.String), (false, DbType.Boolean), ("AVC", DbType.String), ("HEVC", DbType.String), ("To HEVC", DbType.String),
                    (0L, DbType.Int64), (source, DbType.Int64), (output is { } o ? o : DBNull.Value, DbType.Int64), (100.0, DbType.Double), (400.0, DbType.Double),
                    When(finished.AddHours(-2)), When(started ? finished.AddHours(-1) : null), When(end),
                ];
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO "TranscodeJobs" ("Title", "SourcePath", "Status", "Trigger", "Encoder", "Hardware", "SourceCodec", "TargetCodec",
                        "RuleName", "Position", "SourceSize", "OutputSize", "EncodeSeconds", "DurationSeconds", "Queued", "Started", "Finished")
                    VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14, @p15, @p16)
                    """;
                for (var i = 0; i < values.Length; i++)
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = $"@p{i}";
                    parameter.Value = values[i].Value;
                    parameter.DbType = values[i].Type;
                    command.Parameters.Add(parameter);
                }

                await command.ExecuteNonQueryAsync(ct);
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
