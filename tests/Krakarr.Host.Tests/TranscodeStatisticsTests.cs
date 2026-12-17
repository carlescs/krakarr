using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Re-encoding statistics, on both databases.</summary>
public abstract class TranscodeStatisticsTests(KrakarrFactory factory)
{
    [Fact]
    public async Task Statistics_sum_finished_jobs_by_period_and_encoder()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        // Days start at the browser's midnight: a non-UTC offset, which PostgreSQL only takes once converted to UTC.
        const string encoder = "stats_test_vaapi";
        var now = DateTimeOffset.UtcNow;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            TranscodeJob Job(TranscodeJobStatus status, long source, long? output, DateTimeOffset finished) => new()
            {
                Title = "Stats", SourcePath = "/data/movies/Stats/a.mkv", Status = status, Encoder = encoder, Hardware = true,
                SourceCodec = "AVC", TargetCodec = "HEVC", RuleName = "stats rule", SourceSize = source, OutputSize = output,
                EncodeSeconds = 100, DurationSeconds = 200, Finished = finished,
            };
            db.TranscodeJobs.AddRange(
                Job(TranscodeJobStatus.Succeeded, 1000, 400, now.AddHours(-1)),
                Job(TranscodeJobStatus.Succeeded, 2000, 1000, now.AddDays(-3)),
                Job(TranscodeJobStatus.Failed, 3000, null, now.AddDays(-2)),
                Job(TranscodeJobStatus.Succeeded, 5000, 2000, now.AddDays(-45)));
            await db.SaveChangesAsync(ct);
        }

        var month = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/stats?days=30&offset=120", ct);
        Assert.Equal("day", month.GetProperty("bucket").GetString());
        Assert.Equal(30, month.GetProperty("timeline").GetArrayLength());
        var totals = month.GetProperty("encoders").EnumerateArray().Single(e => e.GetProperty("encoder").GetString() == encoder).GetProperty("totals");
        Assert.Equal(2, totals.GetProperty("encoded").GetInt32());
        Assert.Equal(1, totals.GetProperty("failed").GetInt32());
        Assert.Equal(2, totals.GetProperty("hardwareEncodes").GetInt32());
        Assert.Equal(3000, totals.GetProperty("sourceBytes").GetInt64());
        Assert.Equal(1400, totals.GetProperty("outputBytes").GetInt64());
        Assert.Equal(200, totals.GetProperty("encodeSeconds").GetDouble());
        Assert.Equal(400, totals.GetProperty("mediaSeconds").GetDouble());
        Assert.True(month.GetProperty("timeline").EnumerateArray().Sum(b => b.GetProperty("savedBytes").GetInt64()) >= 1600);
        Assert.Contains(month.GetProperty("rules").EnumerateArray(), r => r.GetProperty("rule").GetString() == "stats rule");

        var all = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/stats?days=0&offset=-300", ct);
        Assert.Equal("month", all.GetProperty("bucket").GetString());
        Assert.True(all.GetProperty("timeline").GetArrayLength() >= 2);
        var allTotals = all.GetProperty("encoders").EnumerateArray().Single(e => e.GetProperty("encoder").GetString() == encoder).GetProperty("totals");
        Assert.Equal(3, allTotals.GetProperty("encoded").GetInt32());

        foreach (var days in new[] { 7, 90, 365 })
        {
            var period = await client.GetAsync($"/api/v1/transcoding/stats?days={days}&offset=-420", ct);
            Assert.Equal(HttpStatusCode.OK, period.StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/transcoding/stats?days=12", ct)).StatusCode);
    }
}

public sealed class TranscodeStatisticsSqliteTests(KrakarrFactory factory) : TranscodeStatisticsTests(factory), IClassFixture<KrakarrFactory>;

public sealed class TranscodeStatisticsPostgresTests : TranscodeStatisticsTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public TranscodeStatisticsPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
