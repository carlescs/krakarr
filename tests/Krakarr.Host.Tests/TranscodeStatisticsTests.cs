using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Transcoding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Re-encoding statistics, on both databases.</summary>
public abstract class TranscodeStatisticsTests(KrakarrFactory factory)
{
    /// <summary>Saves finished jobs and adds them to the statistics, as the runner does.</summary>
    private async Task<List<int>> FinishAsync(params TranscodeJob[] jobs)
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        foreach (var job in jobs)
        {
            db.TranscodeJobs.Add(job);
            await TranscodeStatsRecorder.AddAsync(db, job, ct);
            await db.SaveChangesAsync(ct);
        }

        return jobs.Select(j => j.Id).ToList();
    }

    private static TranscodeJob Job(string encoder, TranscodeJobStatus status, long source, long? output, DateTimeOffset finished) => new()
    {
        Title = "Stats", SourcePath = "/data/movies/Stats/a.mkv", Status = status, Encoder = encoder, Hardware = true,
        SourceCodec = "AVC", TargetCodec = "HEVC", RuleName = "stats rule", SourceSize = source, OutputSize = output,
        EncodeSeconds = 100, DurationSeconds = 200, Trigger = TranscodeTrigger.Scan,
        Queued = finished.AddMinutes(-30), Started = finished.AddMinutes(-20), Finished = finished,
    };

    private static JsonElement Encoder(JsonElement stats, string encoder) =>
        stats.GetProperty("encoders").EnumerateArray().Single(e => e.GetProperty("encoder").GetString() == encoder).GetProperty("totals");

    [Fact]
    public async Task Statistics_sum_finished_jobs_by_period_and_encoder()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        // Days start at the browser's midnight: a non-UTC offset, which PostgreSQL only takes once converted to UTC.
        const string encoder = "stats_test_vaapi";
        var now = DateTimeOffset.UtcNow;
        // The first two finish in the same hour with the same keys: they share a row.
        await FinishAsync(
            Job(encoder, TranscodeJobStatus.Succeeded, 1000, 400, now.AddMinutes(-1)),
            Job(encoder, TranscodeJobStatus.Succeeded, 2000, 1000, now.AddMinutes(-1)),
            Job(encoder, TranscodeJobStatus.Failed, 3000, null, now.AddDays(-2)),
            Job(encoder, TranscodeJobStatus.Succeeded, 5000, 2000, now.AddDays(-45)));

        var month = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/stats?days=30&offset=120", ct);
        Assert.Equal("day", month.GetProperty("bucket").GetString());
        Assert.Equal(30, month.GetProperty("timeline").GetArrayLength());
        var totals = Encoder(month, encoder);
        Assert.Equal(2, totals.GetProperty("encoded").GetInt32());
        Assert.Equal(1, totals.GetProperty("failed").GetInt32());
        Assert.Equal(2, totals.GetProperty("hardwareEncodes").GetInt32());
        Assert.Equal(3000, totals.GetProperty("sourceBytes").GetInt64());
        Assert.Equal(1400, totals.GetProperty("outputBytes").GetInt64());
        Assert.Equal(200, totals.GetProperty("encodeSeconds").GetDouble());
        Assert.Equal(400, totals.GetProperty("mediaSeconds").GetDouble());
        Assert.Equal(1800, totals.GetProperty("waitSeconds").GetDouble());
        Assert.Equal(1000, totals.GetProperty("maxSavedBytes").GetInt64());
        Assert.True(month.GetProperty("timeline").EnumerateArray().Sum(b => b.GetProperty("savedBytes").GetInt64()) >= 1600);
        Assert.Contains(month.GetProperty("rules").EnumerateArray(), r => r.GetProperty("rule").GetString() == "stats rule");
        Assert.Contains(month.GetProperty("triggers").EnumerateArray(), t => t.GetProperty("trigger").GetString() == "Scan");
        Assert.NotEmpty(month.GetProperty("libraries").EnumerateArray());
        Assert.Equal(JsonValueKind.String, month.GetProperty("since").ValueKind);

        var all = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/stats?days=0&offset=-300", ct);
        Assert.Equal("month", all.GetProperty("bucket").GetString());
        Assert.True(all.GetProperty("timeline").GetArrayLength() >= 2);
        Assert.Equal(3, Encoder(all, encoder).GetProperty("encoded").GetInt32());

        // Half-hour offsets work too.
        foreach (var (days, offset) in new[] { (7, -420), (90, 330), (365, 345) })
        {
            var period = await client.GetAsync($"/api/v1/transcoding/stats?days={days}&offset={offset}", ct);
            Assert.Equal(HttpStatusCode.OK, period.StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/transcoding/stats?days=12", ct)).StatusCode);
    }

    [Fact]
    public async Task Statistics_outlive_the_history()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        const string encoder = "stats_history_x265";
        var now = DateTimeOffset.UtcNow;
        var ids = await FinishAsync(
            Job(encoder, TranscodeJobStatus.Succeeded, 1000, 600, now.AddHours(-3)),
            Job(encoder, TranscodeJobStatus.Skipped, 1000, 990, now.AddHours(-2)),
            Job(encoder, TranscodeJobStatus.Failed, 1000, null, now.AddHours(-1)));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/transcoding/jobs/{ids[0]}", ct)).StatusCode);
        (await client.PostAsJsonAsync("/api/v1/transcoding/jobs/bulk/delete", new { ids = ids.Skip(1) }, ct)).EnsureSuccessStatusCode();
        using (var scope = factory.Services.CreateScope())
            Assert.False(await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().TranscodeJobs.AnyAsync(j => ids.Contains(j.Id), ct));

        var stats = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/stats?days=7", ct);
        var totals = Encoder(stats, encoder);
        Assert.Equal(1, totals.GetProperty("encoded").GetInt32());
        Assert.Equal(1, totals.GetProperty("skipped").GetInt32());
        Assert.Equal(1, totals.GetProperty("failed").GetInt32());
        Assert.Equal(400, totals.GetProperty("sourceBytes").GetInt64() - totals.GetProperty("outputBytes").GetInt64());

        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/status", ct);
        Assert.True(status.GetProperty("stats").GetProperty("encoded").GetInt32() >= 1);
    }

    [Fact]
    public async Task Reset_forgets_the_statistics()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        await FinishAsync(Job("stats_reset_x265", TranscodeJobStatus.Succeeded, 1000, 500, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/v1/transcoding/stats", ct)).StatusCode);
        var stats = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/stats?days=0", ct);
        Assert.Equal(0, stats.GetProperty("totals").GetProperty("encoded").GetInt32());
        Assert.Equal(JsonValueKind.Null, stats.GetProperty("since").ValueKind);
    }
}

public sealed class TranscodeStatisticsSqliteTests(KrakarrFactory factory) : TranscodeStatisticsTests(factory), IClassFixture<KrakarrFactory>;

public sealed class TranscodeStatisticsPostgresTests : TranscodeStatisticsTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public TranscodeStatisticsPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
