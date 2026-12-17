using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public sealed class TranscodeApiTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    [Fact]
    public async Task Settings_are_off_by_default_and_validated()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);

        var settings = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/settings", ct);
        Assert.False(settings.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, settings.GetProperty("workers").GetInt32());

        var bad = await client.PutAsJsonAsync("/api/v1/transcoding/settings", new { enabled = true, workers = 9 }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var relative = await client.PutAsJsonAsync("/api/v1/transcoding/settings", new { cacheDirectory = "cache" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, relative.StatusCode);

        var ok = await client.PutAsJsonAsync("/api/v1/transcoding/settings", new { enabled = false, workers = 2, windowStart = "01:00", windowEnd = "07:00" }, ct);
        ok.EnsureSuccessStatusCode();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/status", ct);
        Assert.Equal("01:00", status.GetProperty("windowStart").GetString());
        Assert.Equal(0, status.GetProperty("stats").GetProperty("queued").GetInt32());
    }

    [Fact]
    public async Task Saves_rules_from_the_presets()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);

        var presets = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/presets", ct);
        Assert.Equal(2, presets.GetArrayLength());
        Assert.Equal("Hevc", presets[0].GetProperty("action").GetProperty("codec").GetString());

        (await client.PutAsJsonAsync("/api/v1/transcoding/rules", presets, ct)).EnsureSuccessStatusCode();
        var rules = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/rules", ct);
        Assert.Equal(presets[1].GetProperty("name").GetString(), rules[1].GetProperty("name").GetString());

        var duplicate = await client.PutAsJsonAsync("/api/v1/transcoding/rules", new[] { presets[0], presets[0] }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        var badQuality = await client.PutAsJsonAsync("/api/v1/transcoding/rules", new[] { new { name = "x", action = new { quality = 70 } } }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, badQuality.StatusCode);
    }

    [Fact]
    public async Task Excludes_a_title_and_lists_jobs()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        int movieId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var movie = new Movie { TmdbId = 922_001, Title = "Excluded", Path = "/data/movies/Excluded", QualityProfile = new QualityProfile { Name = "transcode-test" } };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(ct);
            movieId = movie.Id;
            db.TranscodeJobs.Add(new TranscodeJob { Title = "Excluded", SourcePath = "/data/movies/Excluded/a.mkv", MovieId = movieId, Status = TranscodeJobStatus.Skipped, Message = "Not worth it" });
            db.TranscodeJobs.Add(new TranscodeJob { Title = "Excluded", SourcePath = "/data/movies/Excluded/a.mkv", MovieId = movieId });
            await db.SaveChangesAsync(ct);
        }

        var history = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs?status=history&movieId={movieId}", ct);
        Assert.Equal(1, history.GetProperty("total").GetInt32());
        Assert.Equal("a.mkv", history.GetProperty("items")[0].GetProperty("fileName").GetString());
        var active = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs?status=active&movieId={movieId}", ct);
        Assert.Equal(1, active.GetProperty("total").GetInt32());

        (await client.PutAsJsonAsync("/api/v1/transcoding/exclusions", new { movieId, excluded = true }, ct)).EnsureSuccessStatusCode();
        var exclusion = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/exclusions?movieId={movieId}", ct);
        Assert.True(exclusion.GetProperty("excluded").GetBoolean());
        // Excluding drops the title's waiting jobs.
        active = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs?status=active&movieId={movieId}", ct);
        Assert.Equal(0, active.GetProperty("total").GetInt32());

        // Removing a finished job clears its mark.
        var id = history.GetProperty("items")[0].GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/transcoding/jobs/{id}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/transcoding/jobs/{id}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/transcoding/exclusions?movieId=987654", ct)).StatusCode);
    }

    [Fact]
    public async Task Queueing_needs_a_title_or_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/transcoding/queue", new { }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/transcoding/jobs?status=other", ct)).StatusCode);
    }

    [Fact]
    public async Task Statistics_sum_finished_jobs_by_period_and_encoder()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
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

        var month = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/stats?days=30", ct);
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

        var all = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/stats?days=0", ct);
        Assert.Equal("month", all.GetProperty("bucket").GetString());
        Assert.True(all.GetProperty("timeline").GetArrayLength() >= 2);
        var allTotals = all.GetProperty("encoders").EnumerateArray().Single(e => e.GetProperty("encoder").GetString() == encoder).GetProperty("totals");
        Assert.Equal(3, allTotals.GetProperty("encoded").GetInt32());

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/transcoding/stats?days=12", ct)).StatusCode);
    }
}
