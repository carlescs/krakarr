using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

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

            TranscodeJob Job(TranscodeJobStatus status, long source, long? output, DateTimeOffset? end, bool started = true) => new()
            {
                Title = "Old", SourcePath = "/data/movies/Old/a.mkv", Status = status, Trigger = TranscodeTrigger.Scan, Encoder = "libx265",
                SourceCodec = "AVC", TargetCodec = "HEVC", RuleName = "To HEVC", SourceSize = source, OutputSize = output,
                EncodeSeconds = 100, DurationSeconds = 400, Queued = finished.AddHours(-2), Started = started ? finished.AddHours(-1) : null, Finished = end,
            };
            db.TranscodeJobs.AddRange(
                Job(TranscodeJobStatus.Succeeded, 1000, 400, finished),
                Job(TranscodeJobStatus.Succeeded, 2000, 1500, finished.AddMinutes(10)),
                Job(TranscodeJobStatus.Failed, 3000, null, failed),
                Job(TranscodeJobStatus.Cancelled, 4000, null, finished, started: false),
                Job(TranscodeJobStatus.Queued, 5000, null, null, started: false));
            await db.SaveChangesAsync(ct);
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
