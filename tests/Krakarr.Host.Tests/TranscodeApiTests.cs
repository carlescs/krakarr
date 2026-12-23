using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Core.Jobs;
using Krakarr.Data;
using Krakarr.Transcoding;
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
    public async Task Counts_waiting_and_running_jobs_for_the_menu()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        var before = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/queue/count", ct);
        List<TranscodeJob> jobs;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            jobs =
            [
                new TranscodeJob { Title = "Count running", SourcePath = "/data/movies/Count/r.mkv", Status = TranscodeJobStatus.Running },
                new TranscodeJob { Title = "Count queued 1", SourcePath = "/data/movies/Count/1.mkv" },
                new TranscodeJob { Title = "Count queued 2", SourcePath = "/data/movies/Count/2.mkv" },
                new TranscodeJob { Title = "Count failed", SourcePath = "/data/movies/Count/f.mkv", Status = TranscodeJobStatus.Failed },
            ];
            db.TranscodeJobs.AddRange(jobs);
            await db.SaveChangesAsync(ct);
        }

        try
        {
            var after = await client.GetFromJsonAsync<JsonElement>("/api/v1/transcoding/queue/count", ct);
            Assert.Equal(before.GetProperty("queued").GetInt32() + 2, after.GetProperty("queued").GetInt32());
            Assert.Equal(before.GetProperty("running").GetInt32() + 1, after.GetProperty("running").GetInt32());
        }
        finally
        {
            // The class shares one database, and other tests expect an empty queue.
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            db.TranscodeJobs.RemoveRange(jobs);
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Moves_waiting_jobs_in_the_queue()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        int movieId, runningId;
        int[] ids;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var movie = new Movie { TmdbId = 922_003, Title = "Ordered", Path = "/data/movies/Ordered", QualityProfile = new QualityProfile { Name = "transcode-order" } };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(ct);
            movieId = movie.Id;
            var running = new TranscodeJob { Title = "Running", SourcePath = "/data/movies/Ordered/r.mkv", MovieId = movieId, Status = TranscodeJobStatus.Running };
            // Same position: the id decides until a move numbers them again.
            var jobs = Enumerable.Range(0, 4).Select(i => new TranscodeJob { Title = $"Job {i}", SourcePath = $"/data/movies/Ordered/{i}.mkv", MovieId = movieId }).ToList();
            db.TranscodeJobs.Add(running);
            db.TranscodeJobs.AddRange(jobs);
            await db.SaveChangesAsync(ct);
            runningId = running.Id;
            ids = jobs.Select(j => j.Id).ToArray();
        }

        async Task<int[]> Order()
        {
            var page = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs?status=active&movieId={movieId}", ct);
            return page.GetProperty("items").EnumerateArray().Select(j => j.GetProperty("id").GetInt32()).ToArray();
        }

        Task<HttpResponseMessage> Move(int id, object body) => client.PostAsJsonAsync($"/api/v1/transcoding/jobs/{id}/move", body, ct);

        try
        {
            Assert.Equal([runningId, ids[0], ids[1], ids[2], ids[3]], await Order());

            // Last to first, then first to last, then between two that are already ordered.
            Assert.Equal(HttpStatusCode.NoContent, (await Move(ids[3], new { beforeId = ids[0] })).StatusCode);
            Assert.Equal([runningId, ids[3], ids[0], ids[1], ids[2]], await Order());
            Assert.Equal(HttpStatusCode.NoContent, (await Move(ids[3], new { afterId = ids[2] })).StatusCode);
            Assert.Equal([runningId, ids[0], ids[1], ids[2], ids[3]], await Order());
            Assert.Equal(HttpStatusCode.NoContent, (await Move(ids[0], new { afterId = ids[2] })).StatusCode);
            Assert.Equal([runningId, ids[1], ids[2], ids[0], ids[3]], await Order());
            Assert.Equal(HttpStatusCode.NoContent, (await Move(ids[3], new { beforeId = ids[2] })).StatusCode);
            Assert.Equal([runningId, ids[1], ids[3], ids[2], ids[0]], await Order());

            // Running jobs stay where they are, and a move needs exactly one neighbour.
            Assert.Equal(HttpStatusCode.Conflict, (await Move(runningId, new { afterId = ids[0] })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Move(ids[0], new { beforeId = runningId })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Move(ids[0], new { })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Move(ids[0], new { beforeId = 987_654 })).StatusCode);
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            db.TranscodeJobs.RemoveRange(db.TranscodeJobs.Where(j => j.MovieId == movieId));
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Cancels_and_removes_several_jobs_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        int movieId, failedId, doneId, keptId;
        int[] queuedIds;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var movie = new Movie { TmdbId = 922_004, Title = "Bulk", Path = "/data/movies/Bulk", QualityProfile = new QualityProfile { Name = "transcode-bulk" } };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(ct);
            movieId = movie.Id;
            var queued = Enumerable.Range(0, 3).Select(i => new TranscodeJob { Title = $"Bulk {i}", SourcePath = $"/data/movies/Bulk/{i}.mkv", MovieId = movieId }).ToList();
            var failed = new TranscodeJob { Title = "Failed", SourcePath = "/data/movies/Bulk/f.mkv", MovieId = movieId, Status = TranscodeJobStatus.Failed };
            var done = new TranscodeJob { Title = "Done", SourcePath = "/data/movies/Bulk/d.mkv", MovieId = movieId, Status = TranscodeJobStatus.Succeeded };
            db.TranscodeJobs.AddRange(queued);
            db.TranscodeJobs.AddRange(failed, done);
            await db.SaveChangesAsync(ct);
            queuedIds = queued.Select(j => j.Id).ToArray();
            (failedId, doneId, keptId) = (failed.Id, done.Id, queued[2].Id);
        }

        async Task<int[]> Ids(string status)
        {
            var page = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs?status={status}&movieId={movieId}", ct);
            return page.GetProperty("items").EnumerateArray().Select(j => j.GetProperty("id").GetInt32()).ToArray();
        }

        async Task<int[]> SelectableIds(string status)
        {
            var ids = await client.GetFromJsonAsync<int[]>($"/api/v1/transcoding/jobs/ids?status={status}&movieId={movieId}", ct);
            Assert.NotNull(ids);
            return ids;
        }

        // Two waiting jobs are cancelled (and stay in the history); a finished one is removed; unknown ids are ignored.
        var response = await client.PostAsJsonAsync("/api/v1/transcoding/jobs/bulk/delete", new { ids = new[] { queuedIds[0], queuedIds[1], failedId, 987_654 } }, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(2, result.GetProperty("cancelled").GetInt32());
        Assert.Equal(1, result.GetProperty("removed").GetInt32());
        Assert.Equal(0, result.GetProperty("stopped").GetInt32());
        Assert.Equal([keptId], await Ids("active"));
        Assert.Equal([doneId, queuedIds[1], queuedIds[0]], await Ids("history"));
        // The ids endpoint lists every job of a list in the same order, for "Select all" across pages.
        Assert.Equal([keptId], await SelectableIds("active"));
        Assert.Equal([doneId, queuedIds[1], queuedIds[0]], await SelectableIds("history"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/transcoding/jobs/ids?status=other", ct)).StatusCode);

        // Cancels the last one too, so no job of this test stays waiting.
        (await client.PostAsJsonAsync("/api/v1/transcoding/jobs/bulk/delete", new { ids = new[] { keptId } }, ct)).EnsureSuccessStatusCode();
        Assert.Empty(await Ids("active"));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/transcoding/jobs/bulk/delete", new { ids = Array.Empty<int>() }, ct)).StatusCode);
    }

    [Fact]
    public async Task Tells_where_a_job_is_listed()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        int[] queuedIds;
        int doneId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var movie = new Movie { TmdbId = 922_006, Title = "Where", Path = "/data/movies/Where", QualityProfile = new QualityProfile { Name = "transcode-where" } };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(ct);
            var queued = Enumerable.Range(0, 2).Select(i => new TranscodeJob { Title = $"Where {i}", SourcePath = $"/data/movies/Where/{i}.mkv", MovieId = movie.Id }).ToList();
            var done = new TranscodeJob { Title = "Where done", SourcePath = "/data/movies/Where/d.mkv", MovieId = movie.Id, Status = TranscodeJobStatus.Succeeded };
            db.TranscodeJobs.AddRange(queued);
            db.TranscodeJobs.Add(done);
            await db.SaveChangesAsync(ct);
            queuedIds = queued.Select(j => j.Id).ToArray();
            doneId = done.Id;
        }

        try
        {
            async Task<int> IndexIn(string status, int id)
            {
                var all = await client.GetFromJsonAsync<int[]>($"/api/v1/transcoding/jobs/ids?status={status}", ct);
                return Array.IndexOf(all!, id);
            }

            foreach (var (id, status) in new[] { (queuedIds[0], "active"), (queuedIds[1], "active"), (doneId, "history") })
            {
                var position = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs/{id}/position", ct);
                Assert.Equal(status, position.GetProperty("status").GetString());
                Assert.Equal(await IndexIn(status, id), position.GetProperty("index").GetInt32());
            }

            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/transcoding/jobs/987654/position", ct)).StatusCode);
        }
        finally
        {
            (await client.PostAsJsonAsync("/api/v1/transcoding/jobs/bulk/delete", new { ids = queuedIds }, ct)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Lists_the_progress_of_running_jobs_whoever_queued_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        int movieId, jobId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var movie = new Movie { TmdbId = 922_002, Title = "Encoding", Path = "/data/movies/Encoding", QualityProfile = new QualityProfile { Name = "transcode-progress" } };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(ct);
            movieId = movie.Id;
            var job = new TranscodeJob { Title = "Encoding", SourcePath = "/data/movies/Encoding/a.mkv", MovieId = movieId, Status = TranscodeJobStatus.Running, OwnerId = 9_999 };
            db.TranscodeJobs.Add(job);
            await db.SaveChangesAsync(ct);
            jobId = job.Id;
        }

        // Queued by someone else: the admin's tasks menu doesn't list it, the re-encoding queue still shows how far it got.
        var tasks = factory.Services.GetRequiredService<BackgroundTasks>();
        var taskId = TranscodeRunner.TaskId(jobId);
        tasks.Queue(taskId, TranscodeRunner.TaskKind, "Re-encode Encoding", null, ownerId: 9_999);
        try
        {
            tasks.Stage(taskId, "Encoding to HEVC with libx265");
            tasks.Report(taskId, 42.6);

            var active = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs?status=active&movieId={movieId}", ct);
            var progress = active.GetProperty("items")[0].GetProperty("progress");
            Assert.Equal(jobId, progress.GetProperty("jobId").GetInt32());
            Assert.Equal("Encoding to HEVC with libx265", progress.GetProperty("stage").GetString());
            Assert.Equal(42, progress.GetProperty("percent").GetDouble());
        }
        finally
        {
            tasks.Complete(taskId, false, "Test over");
            tasks.Dismiss(taskId);
        }
    }

    [Fact]
    public async Task A_scan_started_from_the_page_reports_to_whoever_started_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var tasks = factory.Services.GetRequiredService<BackgroundTasks>();
        var requests = factory.Services.GetRequiredService<TranscodeScanRequests>();
        Assert.Null(requests.Add(4_242));
        try
        {
            // Re-encoding is off by default: a scan asked for says so rather than doing nothing silently.
            using (var scope = factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<TranscodeScanTask>().ExecuteAsync(ct);
            var task = tasks.Find(TranscodeScanTask.TaskId);
            Assert.NotNull(task);
            Assert.Equal("Re-encoding is off", task.Message);
            Assert.Single(tasks.For(new BackgroundTaskViewer(4_242, false)), t => t.Id == TranscodeScanTask.TaskId);
            Assert.DoesNotContain(tasks.For(new BackgroundTaskViewer(1, true)), t => t.Id == TranscodeScanTask.TaskId);
            Assert.Null(requests.Take());
        }
        finally
        {
            tasks.Dismiss(TranscodeScanTask.TaskId);
        }

        // Scheduled scans (no request) leave the tasks menu alone.
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<TranscodeScanTask>().ExecuteAsync(ct);
        Assert.Null(tasks.Find(TranscodeScanTask.TaskId));

        Assert.Equal("Queued 3 of 1,200 file(s)", TranscodeScanTask.Describe(new(1200, 3, 3, [], null)));
        Assert.Equal("Nothing to queue in 1,200 file(s): rule: in the library for less than 14 days",
            TranscodeScanTask.Describe(new(1200, 0, 0, [], "rule: in the library for less than 14 days")));
    }

    [Fact]
    public async Task Shows_a_job_with_comparable_statistics()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        int jobId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var job = new TranscodeJob
            {
                Title = "Detail", SourcePath = "/data/movies/Detail/detail.mkv", Status = TranscodeJobStatus.Succeeded, Encoder = "detail_enc", Hardware = true,
                SourceCodec = "AVC", TargetCodec = "DetailCodec", SourceSize = 8_000, OutputSize = 2_000, EncodeSeconds = 50, DurationSeconds = 100,
            };
            db.TranscodeJobs.Add(job);
            db.TranscodeStats.AddRange(
                new TranscodeStat { Hour = 1, Status = TranscodeJobStatus.Succeeded, Encoder = "detail_enc", Hardware = true, SourceCodec = "AVC", TargetCodec = "DetailCodec",
                    Count = 2, SourceBytes = 10_000, OutputBytes = 6_000, EncodeSeconds = 100, MediaSeconds = 100 },
                new TranscodeStat { Hour = 1, Status = TranscodeJobStatus.Succeeded, Encoder = "other_enc", SourceCodec = "AVC", TargetCodec = "DetailCodec",
                    Count = 1, SourceBytes = 1_000, OutputBytes = 500 });
            await db.SaveChangesAsync(ct);
            jobId = job.Id;
        }

        try
        {
            var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs/{jobId}", ct);
            Assert.Equal("detail.mkv", detail.GetProperty("job").GetProperty("fileName").GetString());
            Assert.Equal("/data/movies/Detail/detail.mkv", detail.GetProperty("sourcePath").GetString());
            Assert.Equal(100, detail.GetProperty("durationSeconds").GetDouble());
            Assert.False(detail.GetProperty("inLibrary").GetBoolean());
            var comparison = detail.GetProperty("comparison");
            Assert.Equal(2, comparison.GetProperty("encoder").GetProperty("encoded").GetInt32());
            Assert.Equal(3, comparison.GetProperty("codecs").GetProperty("encoded").GetInt32());
            Assert.True(comparison.GetProperty("all").GetProperty("encoded").GetInt32() >= 3);

            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/transcoding/jobs/987654", ct)).StatusCode);
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            db.TranscodeStats.RemoveRange(db.TranscodeStats.Where(s => s.TargetCodec == "DetailCodec"));
            db.TranscodeJobs.RemoveRange(db.TranscodeJobs.Where(j => j.Id == jobId));
            await db.SaveChangesAsync(ct);
        }
    }

    [Fact]
    public async Task Queueing_needs_a_title_or_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/transcoding/queue", new { }, ct)).StatusCode);
        // A run's own options are checked like a rule's.
        var badOptions = await client.PostAsJsonAsync("/api/v1/transcoding/queue", new { movieId = 1, options = new { quality = 70 } }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, badOptions.StatusCode);
        Assert.Contains("quality must be between 0 and 51", await badOptions.Content.ReadAsStringAsync(ct));
        var badPreview = await client.PostAsJsonAsync("/api/v1/transcoding/preview", new { movieId = 1, options = new { codec = "Av1", encoder = "libx265" } }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, badPreview.StatusCode);
        var keepBothPreview = await client.PostAsJsonAsync("/api/v1/transcoding/preview", new { movieId = 1, options = new { keepOriginal = true } }, ct);
        Assert.Equal(HttpStatusCode.OK, keepBothPreview.StatusCode);
        var badRule = await client.PutAsJsonAsync("/api/v1/transcoding/rules", new[] { new { name = "Rule", action = new { keepOriginal = true } } }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, badRule.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/transcoding/jobs?status=history&trigger=Custom", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/transcoding/jobs?status=other", ct)).StatusCode);
    }
}
