using Krakarr.Core.Domain;
using Krakarr.Core.Health;
using Krakarr.Core.Jobs;
using Krakarr.Core.Querying;
using Krakarr.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Transcoding;

public sealed record TranscodeStatsDto(long SavedBytes, int Encoded, int Failed, int Skipped, int Queued, int Running);
/// <summary>Jobs waiting and running, for the sidebar badge.</summary>
public sealed record TranscodeQueueCountDto(int Queued, int Running);
public sealed record TranscodeStatusDto(bool Enabled, bool Paused, bool InWindow, bool CanPause, string? WindowStart, string? WindowEnd, TranscodeStatsDto Stats);

public sealed record TranscodeJobDto(
    int Id, string Title, int? MovieId, int? SeriesId, string FileName, TranscodeJobStatus Status, TranscodeTrigger Trigger, string? RuleName,
    DateTimeOffset Queued, DateTimeOffset? Started, DateTimeOffset? Finished, string? SourceCodec, string? TargetCodec, string? Encoder,
    bool Hardware, long SourceSize, long? OutputSize, double? EncodeSeconds, string? Message, TranscodeProgressDto? Progress);

/// <summary>Where a running job is: its stage (e.g. "Encoding to HEVC with hevc_vaapi"), how far that stage got and the time it has left.</summary>
public sealed record TranscodeProgressDto(int JobId, string? Stage, double? Percent, double? RemainingSeconds);

/// <summary>Which list a job is in (<c>active</c> or <c>history</c>) and its place there (0-based), for links to it.</summary>
public sealed record TranscodeJobPositionDto(int Id, string Status, int Index);

/// <summary>
/// A job with what its page shows beyond the list: the whole path, the video's length, whether its file is still in the
/// library, and the stored statistics of comparable re-encodes (same encoder, same codecs, all), to set it against.
/// </summary>
/// <paramref name="Options"/>: the encoding options of a run given them by hand (<see cref="TranscodeTrigger.Custom"/>).
public sealed record TranscodeJobDetailDto(
    TranscodeJobDto Job, string SourcePath, double? DurationSeconds, bool InLibrary, TranscodeComparisonDto Comparison, TranscodeAction? Options = null);

/// <summary>All-time totals of finished re-encodes: every one, those with the job's encoder and those with its codecs (null when it has none).</summary>
public sealed record TranscodeComparisonDto(TranscodeTotalsDto All, TranscodeTotalsDto? Encoder, TranscodeTotalsDto? Codecs);

public sealed record TranscodeJobPageDto(IReadOnlyList<TranscodeJobDto> Items, int Page, int PageSize, int Total);

/// <summary>
/// Which files to check: a movie, a series (or one season of it), or one file. <paramref name="Rules"/> previews unsaved
/// rules. <paramref name="Force"/> ignores the rules' conditions (see <see cref="TranscodeTrigger.Forced"/>).
/// <paramref name="Options"/> encodes the files with these options for this run alone, instead of any rule (see
/// <see cref="TranscodeTrigger.Custom"/>).
/// </summary>
public sealed record TranscodeScopeRequest(
    int? MovieId = null, int? SeriesId = null, int? SeasonNumber = null, int? MovieFileId = null, int? EpisodeFileId = null,
    List<TranscodeRule>? Rules = null, bool Force = false, TranscodeAction? Options = null)
{
    public TranscodeTrigger Trigger => (Options, Force) switch
    {
        (not null, _) => TranscodeTrigger.Custom,
        (null, true) => TranscodeTrigger.Forced,
        _ => TranscodeTrigger.Manual,
    };

    /// <summary>What's wrong with <see cref="Options"/>, as a validation problem, or null.</summary>
    public IResult? OptionsProblem() => Options is not null && CustomTranscode.Validate(Options) is { } problem
        ? Results.ValidationProblem(new Dictionary<string, string[]> { ["options"] = [problem] })
        : null;

    public bool Empty => MovieId is null && SeriesId is null && MovieFileId is null && EpisodeFileId is null;
    public TranscodeScope Scope => new(MovieId, SeriesId, SeasonNumber, MovieFileId, EpisodeFileId);
}

/// <summary>What a bulk delete did: waiting jobs cancelled, running ones told to stop, finished ones removed from the history.</summary>
public sealed record TranscodeBulkDeleteResult(int Cancelled, int Stopped, int Removed);

public sealed record TranscodeExclusionDto(int? MovieId, int? SeriesId, bool Excluded);

public static class TranscodeEndpoints
{
    public const int MaxPageSize = 200;

    /// <summary>
    /// History sort keys: newest first by default (the order <see cref="JobPositionAsync"/> counts in). Space saved and
    /// speed are unknown (last) for jobs that didn't finish an encode.
    /// </summary>
    internal static readonly SortMap<TranscodeJob> HistorySort = new SortMap<TranscodeJob>(j => j.Id, "added")
        .Add("added", j => j.Id, defaultDesc: true)
        .Add("finished", j => j.Finished, defaultDesc: true)
        .Add("title", j => j.Title.ToLower())
        .Add("size", j => j.SourceSize, defaultDesc: true)
        .Add("saved", j => j.SourceSize - j.OutputSize, defaultDesc: true)
        .Add("savedPercent", j => j.SourceSize > 0 && j.OutputSize != null ? (double?)(j.SourceSize - j.OutputSize.Value) / j.SourceSize : null, defaultDesc: true)
        .Add("encodeTime", j => j.EncodeSeconds, defaultDesc: true)
        .Add("speed", j => j.EncodeSeconds > 0 ? j.DurationSeconds / j.EncodeSeconds : null, defaultDesc: true);

    /// <summary>The history's filters (<c>outcome</c>, <c>trigger</c>, <c>hardware</c>, <c>q</c>); the queue ignores them.</summary>
    public sealed record HistoryFilter(string? Outcome, string? Trigger, bool? Hardware, string? Q);

    public static IEndpointRouteBuilder MapTranscodeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/transcoding").WithTags("Re-encoding");

        group.MapGet("/status", StatusAsync);
        group.MapGet("/queue/count", QueueCountAsync);
        // days: 7, 30, 90, 365 or 0 (all time); offset: the browser's minutes from UTC, so days start at its midnight.
        group.MapGet("/stats", StatisticsAsync);
        // Forgets the stored statistics; the history stays.
        group.MapDelete("/stats", async (TranscodeStatistics statistics, Krakarr.Core.Events.IEventHub events, CancellationToken ct) =>
        {
            await statistics.ResetAsync(ct);
            await events.PublishAsync(TranscodeEvents.QueueUpdated, null, ct);
            return Results.NoContent();
        });
        group.MapPost("/pause", (TranscodeWorker worker) => { worker.Pause(); return Results.NoContent(); });
        group.MapPost("/resume", (TranscodeWorker worker) => { worker.Resume(); return Results.NoContent(); });

        // Tool paths and the cache directory decide what runs and where it writes: admins only (see RoleAccess).
        group.MapGet("/settings", (ISettingsService settings, CancellationToken ct) => settings.GetAsync<TranscodeSettings>(ct));
        group.MapPut("/settings", SaveSettingsAsync);

        group.MapGet("/rules", async (ISettingsService settings, CancellationToken ct) => (await settings.GetAsync<TranscodeRuleSet>(ct)).Rules);
        group.MapPut("/rules", SaveRulesAsync);
        group.MapGet("/presets", () => TranscodeRuleSet.Presets);

        group.MapGet("/encoders", async (ISettingsService settings, EncoderDetection detection, CancellationToken ct) =>
            detection.Current ?? await detection.GetAsync(await settings.GetAsync<TranscodeSettings>(ct), ct));
        group.MapPost("/encoders/detect", async (ISettingsService settings, EncoderDetection detection, IHealthMonitor health, CancellationToken ct) =>
        {
            var result = await detection.DetectAsync(await settings.GetAsync<TranscodeSettings>(ct), ct);
            health.RequestCheck();
            return result;
        });

        // Lists the files the rules (saved, or the ones sent) would re-encode, without queuing anything. For the whole
        // library it answers as the library scan would (minimum age, "not worth it" marks); for a title or file, as
        // queuing it by hand (or forcing it) would.
        group.MapPost("/preview", PreviewAsync);

        // Queues the files of a movie, series, season or single file that a rule matches (by hand: ignores the minimum
        // age and "not worth it" marks; forced: any file not already in a rule's target codec).
        group.MapPost("/queue", QueueAsync);
        // Runs the library scan now; what it queued shows in the caller's tasks menu.
        group.MapPost("/scan", ScanAsync);

        // status: active (queued and running, in order) or history (finished, newest first).
        group.MapGet("/jobs", ListJobsAsync);
        // Every job id of a list in its order (capped like bulk requests), for "Select all" across pages.
        group.MapGet("/jobs/ids", ListJobIdsAsync);
        // Where a job is in the page's lists, so a link to it (e.g. from the tasks menu) can open its tab and scroll to it.
        group.MapGet("/jobs/{id:int}/position", JobPositionAsync);
        // One job with its full path and the statistics of comparable re-encodes, for its page.
        group.MapGet("/jobs/{id:int}", GetJobAsync);
        group.MapDelete("/jobs/{id:int}", DeleteJobAsync);
        group.MapPost("/jobs/{id:int}/retry", RetryJobAsync);
        // Cancels, stops or removes several jobs at once, each as DELETE /jobs/{id} would.
        group.MapPost("/jobs/bulk/delete", BulkDeleteJobsAsync);
        // Moves a waiting job right before or after another waiting one.
        group.MapPost("/jobs/{id:int}/move", MoveJobAsync);
        // Removes failed and cancelled jobs from the history.
        group.MapDelete("/jobs", ClearFailedAsync);

        group.MapGet("/exclusions", GetExclusionAsync);
        group.MapPut("/exclusions", SetExclusionAsync);
        return app;
    }

    private static async Task<TranscodeStatusDto> StatusAsync(KrakarrDbContext db, ISettingsService settings, TranscodeWorker worker, CancellationToken ct)
    {
        var s = await settings.GetAsync<TranscodeSettings>(ct);
        var state = worker.State;
        // Finished jobs come from the stored statistics (they outlive the history), waiting and running ones from the queue.
        var finished = await db.TranscodeStats.AsNoTracking().GroupBy(x => x.Status)
            .Select(g => new { Status = g.Key, Count = g.Sum(x => x.Count), Saved = g.Sum(x => x.SourceBytes - x.OutputBytes) }).ToListAsync(ct);
        var active = await db.TranscodeJobs.AsNoTracking().Where(j => j.Status == TranscodeJobStatus.Queued || j.Status == TranscodeJobStatus.Running)
            .GroupBy(j => j.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        int Finished(TranscodeJobStatus status) => finished.FirstOrDefault(c => c.Status == status)?.Count ?? 0;
        int Active(TranscodeJobStatus status) => active.FirstOrDefault(c => c.Status == status)?.Count ?? 0;
        var saved = finished.FirstOrDefault(c => c.Status == TranscodeJobStatus.Succeeded)?.Saved ?? 0;
        return new(s.Enabled, state.Paused, state.InWindow, state.CanPauseProcesses, s.WindowStart, s.WindowEnd,
            new(saved, Finished(TranscodeJobStatus.Succeeded), Finished(TranscodeJobStatus.Failed), Finished(TranscodeJobStatus.Skipped),
                Active(TranscodeJobStatus.Queued), Active(TranscodeJobStatus.Running)));
    }

    private static async Task<TranscodeQueueCountDto> QueueCountAsync(KrakarrDbContext db, CancellationToken ct)
    {
        var counts = await db.TranscodeJobs.AsNoTracking()
            .Where(j => j.Status == TranscodeJobStatus.Queued || j.Status == TranscodeJobStatus.Running)
            .GroupBy(j => j.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        int Count(TranscodeJobStatus status) => counts.FirstOrDefault(c => c.Status == status)?.Count ?? 0;
        return new(Count(TranscodeJobStatus.Queued), Count(TranscodeJobStatus.Running));
    }

    private static async Task<IResult> StatisticsAsync(TranscodeStatistics statistics, int? days, int? offset, CancellationToken ct)
    {
        var period = days ?? 30;
        if (period != 0 && !TranscodeStatistics.Periods.Contains(period))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["days"] = [$"Use 0 (all time) or one of {string.Join(", ", TranscodeStatistics.Periods)}"] });
        return Results.Ok(await statistics.GetAsync(period == 0 ? null : period, TimeSpan.FromMinutes(offset ?? 0), ct));
    }

    private static async Task<IResult> SaveSettingsAsync(TranscodeSettings incoming, ISettingsService settings, TranscodeWorker worker, IHealthMonitor health, CancellationToken ct)
    {
        if (incoming.Validate() is { } error) return Results.ValidationProblem(new Dictionary<string, string[]> { ["settings"] = [error] });
        await settings.SaveAsync(incoming, ct);
        worker.Wake();
        health.RequestCheck();
        return Results.Ok(incoming);
    }

    private static async Task<IResult> SaveRulesAsync(List<TranscodeRule> rules, ISettingsService settings, IHealthMonitor health, CancellationToken ct)
    {
        var set = new TranscodeRuleSet { Rules = rules.Select(r => r with { Name = r.Name.Trim() }).ToList() };
        if (set.Validate() is { } error) return Results.ValidationProblem(new Dictionary<string, string[]> { ["rules"] = [error] });
        await settings.SaveAsync(set, ct);
        health.RequestCheck();
        return Results.Ok(set.Rules);
    }

    private static IResult ScanAsync(HttpContext http, IScheduledTaskManager tasks, TranscodeScanRequests requests)
    {
        var previous = requests.Add(MediaSubscriptions.GetUserId(http.User));
        var result = tasks.Trigger(nameof(TranscodeScanTask)[..^4]);
        if (result != TaskTriggerResult.Started) requests.Restore(previous);
        return result switch
        {
            TaskTriggerResult.NotFound => Results.NotFound(),
            TaskTriggerResult.AlreadyRunning => Results.Problem("A scan is already running", statusCode: StatusCodes.Status409Conflict),
            _ => Results.Accepted(),
        };
    }

    private static async Task<IResult> PreviewAsync(TranscodeScopeRequest? req, TranscodeScanner scanner, CancellationToken ct)
    {
        if (req?.OptionsProblem() is { } problem) return problem;
        var trigger = req is null || (req.Empty && !req.Force && req.Options is null) ? TranscodeTrigger.Scan : req.Trigger;
        return Results.Ok(await scanner.ScanAsync(req?.Scope ?? new TranscodeScope(), queue: false, trigger, rules: req?.Rules, options: req?.Options, ct: ct));
    }

    private static async Task<IResult> QueueAsync(TranscodeScopeRequest req, HttpContext http, TranscodeScanner scanner, TranscodeWorker worker, CancellationToken ct)
    {
        if (req.Empty) return Results.Problem("movieId, seriesId, movieFileId or episodeFileId is required", statusCode: StatusCodes.Status400BadRequest);
        if (req.OptionsProblem() is { } problem) return problem;
        var result = await scanner.ScanAsync(req.Scope, queue: true, req.Trigger, MediaSubscriptions.GetUserId(http.User), options: req.Options, ct: ct);
        if (result.Queued > 0) worker.Wake();
        return Results.Ok(result);
    }

    // status: active or history. History only: sort and desc (see HistorySort); outcome (Succeeded, Failed, Skipped or
    // Cancelled), trigger (Manual, Scan, Import, Forced or Custom), hardware and q (title or file name) filter it.
    private static async Task<IResult> ListJobsAsync(KrakarrDbContext db, BackgroundTasks tasks, string? status, int? page, int? pageSize, int? movieId, int? seriesId,
        string? sort, bool? desc, string? outcome, string? trigger, bool? hardware, string? q, CancellationToken ct)
    {
        var size = Math.Clamp(pageSize ?? 50, 1, MaxPageSize);
        var number = Math.Max(1, page ?? 1);
        var list = OrderedJobs(db, status, movieId, seriesId, sort, desc, new(outcome, trigger, hardware, q));
        if (list.Query is not { } ordered) return list.Problem!;

        var total = await ordered.CountAsync(ct);
        var items = await ordered.Skip((number - 1) * size).Take(size).Select(j => new TranscodeJobDto(
            j.Id, j.Title, j.MovieId, j.SeriesId, j.SourcePath, j.Status, j.Trigger, j.RuleName, j.Queued, j.Started, j.Finished,
            j.SourceCodec, j.TargetCodec, j.Encoder, j.Hardware, j.SourceSize, j.OutputSize, j.EncodeSeconds, j.Message, null)).ToListAsync(ct);
        return Results.Ok(new TranscodeJobPageDto(items.Select(i => i with
        {
            FileName = Path.GetFileName(i.FileName),
            Progress = i.Status == TranscodeJobStatus.Running ? TranscodeProgressRelay.Progress(tasks, i.Id) : null,
        }).ToList(), number, size, total));
    }

    private static async Task<IResult> ListJobIdsAsync(KrakarrDbContext db, string? status, int? movieId, int? seriesId,
        string? sort, bool? desc, string? outcome, string? trigger, bool? hardware, string? q, CancellationToken ct)
    {
        var list = OrderedJobs(db, status, movieId, seriesId, sort, desc, new(outcome, trigger, hardware, q));
        if (list.Query is not { } ordered) return list.Problem!;
        return Results.Ok(await ordered.Select(j => j.Id).Take(BulkLimits.MaxIds).ToListAsync(ct));
    }

    private static async Task<IResult> GetJobAsync(int id, KrakarrDbContext db, BackgroundTasks tasks, TranscodeStatistics statistics, CancellationToken ct)
    {
        var job = await db.TranscodeJobs.AsNoTracking().Where(j => j.Id == id).Select(j => new
        {
            Dto = new TranscodeJobDto(
                j.Id, j.Title, j.MovieId, j.SeriesId, j.SourcePath, j.Status, j.Trigger, j.RuleName, j.Queued, j.Started, j.Finished,
                j.SourceCodec, j.TargetCodec, j.Encoder, j.Hardware, j.SourceSize, j.OutputSize, j.EncodeSeconds, j.Message, null),
            j.DurationSeconds, j.MovieFileId, j.EpisodeFileId, j.Options,
        }).FirstOrDefaultAsync(ct);
        if (job is null) return Results.NotFound();
        // Deleting a file clears the job's link to it.
        var inLibrary = job.MovieFileId is not null || job.EpisodeFileId is not null;
        var comparison = await statistics.CompareAsync(job.Dto.Encoder, job.Dto.Hardware, job.Dto.SourceCodec, job.Dto.TargetCodec, ct);
        var dto = job.Dto with
        {
            FileName = Path.GetFileName(job.Dto.FileName),
            Progress = job.Dto.Status == TranscodeJobStatus.Running ? TranscodeProgressRelay.Progress(tasks, id) : null,
        };
        return Results.Ok(new TranscodeJobDetailDto(dto, job.Dto.FileName, job.DurationSeconds, inLibrary, comparison, CustomTranscode.Parse(job.Options)));
    }

    /// <summary>Which of the page's (unfiltered) lists holds the job, and its index there in the order of <see cref="OrderedJobs"/>.</summary>
    private static async Task<IResult> JobPositionAsync(int id, KrakarrDbContext db, CancellationToken ct)
    {
        var job = await db.TranscodeJobs.AsNoTracking().Where(j => j.Id == id).Select(j => new { j.Status, j.Position }).FirstOrDefaultAsync(ct);
        if (job is null) return Results.NotFound();
        var jobs = db.TranscodeJobs.AsNoTracking();
        if (job.Status is not (TranscodeJobStatus.Queued or TranscodeJobStatus.Running))
        {
            // Newest first.
            var newer = await jobs.CountAsync(j => j.Status != TranscodeJobStatus.Queued && j.Status != TranscodeJobStatus.Running && j.Id > id, ct);
            return Results.Ok(new TranscodeJobPositionDto(id, "history", newer));
        }

        // Running jobs first, then by position and id within each group.
        var before = await jobs.CountAsync(j => j.Status == job.Status && (j.Position < job.Position || (j.Position == job.Position && j.Id < id)), ct);
        if (job.Status == TranscodeJobStatus.Queued) before += await jobs.CountAsync(j => j.Status == TranscodeJobStatus.Running, ct);
        return Results.Ok(new TranscodeJobPositionDto(id, "active", before));
    }

    /// <summary>A list's jobs in order, or (<see cref="Query"/> null) the problem with the request.</summary>
    private readonly record struct JobList(IQueryable<TranscodeJob>? Query, IResult? Problem)
    {
        public static JobList Invalid(string key, string message) =>
            new(null, Results.ValidationProblem(new Dictionary<string, string[]> { [key] = [message] }));
    }

    /// <summary>
    /// The jobs of a list in the order it shows them: waiting and running ones (running first, then in the order they run),
    /// or finished ones (newest first unless <paramref name="sort"/> says otherwise, narrowed by <paramref name="filter"/>).
    /// </summary>
    private static JobList OrderedJobs(KrakarrDbContext db, string? status, int? movieId, int? seriesId,
        string? sort = null, bool? desc = null, HistoryFilter? filter = null)
    {
        var query = db.TranscodeJobs.AsNoTracking();
        if (movieId is { } m) query = query.Where(j => j.MovieId == m);
        if (seriesId is { } s) query = query.Where(j => j.SeriesId == s);
        switch (status)
        {
            case null or "" or "active":
                return new(query.Where(j => j.Status == TranscodeJobStatus.Queued || j.Status == TranscodeJobStatus.Running)
                    .OrderByDescending(j => j.Status == TranscodeJobStatus.Running).ThenBy(j => j.Position).ThenBy(j => j.Id), null);
            case "history":
                query = query.Where(j => j.Status != TranscodeJobStatus.Queued && j.Status != TranscodeJobStatus.Running);
                if (filter is not null)
                {
                    var (filtered, error) = ApplyFilter(query, filter);
                    if (error is not null) return JobList.Invalid(error.Value.Key, error.Value.Message);
                    query = filtered;
                }

                return HistorySort.TryApply(query, sort, desc, out var ordered) ? new(ordered, null) : JobList.Invalid("sort", HistorySort.UnknownKeyMessage(sort));
            default:
                return JobList.Invalid("status", "Use active or history");
        }
    }

    /// <summary>The history narrowed by the filters, or the parameter with an unknown value.</summary>
    private static (IQueryable<TranscodeJob> Query, (string Key, string Message)? Error) ApplyFilter(IQueryable<TranscodeJob> query, HistoryFilter filter)
    {
        if (!string.IsNullOrWhiteSpace(filter.Outcome))
        {
            if (!TryParse<TranscodeJobStatus>(filter.Outcome, out var outcome) || outcome is TranscodeJobStatus.Queued or TranscodeJobStatus.Running)
                return (query, ("outcome", "Use Succeeded, Failed, Skipped or Cancelled"));
            query = query.Where(j => j.Status == outcome);
        }

        if (!string.IsNullOrWhiteSpace(filter.Trigger))
        {
            if (!TryParse<TranscodeTrigger>(filter.Trigger, out var trigger)) return (query, ("trigger", "Use Manual, Scan, Import, Forced or Custom"));
            query = query.Where(j => j.Trigger == trigger);
        }

        if (filter.Hardware is { } hardware) query = query.Where(j => j.Hardware == hardware);
        if (!string.IsNullOrWhiteSpace(filter.Q))
        {
            var term = filter.Q.Trim().ToLowerInvariant();
            query = query.Where(j => j.Title.ToLower().Contains(term) || j.SourcePath.ToLower().Contains(term));
        }

        return (query, null);
    }

    private static bool TryParse<TEnum>(string value, out TEnum result) where TEnum : struct, Enum =>
        Enum.TryParse(value.Trim(), ignoreCase: true, out result) && Enum.IsDefined(result) && !int.TryParse(value, out _);

    /// <summary>Cancels a queued or running job; a finished one is removed from the history (which clears a "not worth it" mark).</summary>
    private static async Task<IResult> DeleteJobAsync(int id, KrakarrDbContext db, TranscodeWorker worker, TimeProvider time, Krakarr.Core.Events.IEventHub events, CancellationToken ct)
    {
        var job = await db.TranscodeJobs.FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return Results.NotFound();
        if (job.Status == TranscodeJobStatus.Running)
        {
            return worker.Cancel(id) ? Results.Accepted() : Results.Problem("The job is finishing", statusCode: StatusCodes.Status409Conflict);
        }

        if (job.Status == TranscodeJobStatus.Queued)
        {
            job.Status = TranscodeJobStatus.Cancelled;
            job.Finished = time.GetUtcNow();
            job.Message = "Cancelled before it started";
        }
        else
        {
            db.TranscodeJobs.Remove(job);
        }

        await db.SaveChangesAsync(ct);
        await events.PublishAsync(TranscodeEvents.QueueUpdated, null, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> BulkDeleteJobsAsync(BulkIdsRequest req, KrakarrDbContext db, TranscodeWorker worker, TimeProvider time,
        Krakarr.Core.Events.IEventHub events, CancellationToken ct)
    {
        if (BulkLimits.Clean(req.Ids) is not { } ids) return Results.Problem($"Select between 1 and {BulkLimits.MaxIds} jobs.", statusCode: StatusCodes.Status400BadRequest);
        var now = time.GetUtcNow();
        int cancelled = 0, stopped = 0, removed = 0;
        foreach (var chunk in ids.Chunk(BulkChunk))
        {
            var running = await db.TranscodeJobs.AsNoTracking().Where(j => chunk.Contains(j.Id) && j.Status == TranscodeJobStatus.Running).Select(j => j.Id).ToListAsync(ct);
            stopped += running.Count(worker.Cancel);
            // Finished jobs go first, so the ones cancelled next stay in the history; so do the ones just told to stop,
            // which the worker may already have marked cancelled.
            removed += await db.TranscodeJobs.Where(j => chunk.Contains(j.Id) && !running.Contains(j.Id)
                                                         && j.Status != TranscodeJobStatus.Queued && j.Status != TranscodeJobStatus.Running)
                .ExecuteDeleteAsync(ct);
            cancelled += await db.TranscodeJobs.Where(j => chunk.Contains(j.Id) && j.Status == TranscodeJobStatus.Queued)
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, TranscodeJobStatus.Cancelled).SetProperty(j => j.Finished, now)
                    .SetProperty(j => j.Message, "Cancelled before it started"), ct);
        }

        if (cancelled > 0 || removed > 0)
        {
            await events.PublishAsync(TranscodeEvents.QueueUpdated, null, ct);
            await events.PublishAsync(Krakarr.Core.Events.EventNames.NotificationsUpdated, null, ct);
        }

        return Results.Ok(new TranscodeBulkDeleteResult(cancelled, stopped, removed));
    }

    /// <summary>Job ids updated or deleted per statement of a bulk delete.</summary>
    private const int BulkChunk = 500;

    /// <summary>Queues a finished job's file again, as if by hand (forced again if it was forced, with the same options if it had its own).</summary>
    private static async Task<IResult> RetryJobAsync(int id, HttpContext http, KrakarrDbContext db, TranscodeWorker worker, TimeProvider time, Krakarr.Core.Events.IEventHub events, CancellationToken ct)
    {
        var job = await db.TranscodeJobs.FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return Results.NotFound();
        if (job.IsActive) return Results.Problem("The job is already queued", statusCode: StatusCodes.Status409Conflict);
        if (job.MovieFileId is null && job.EpisodeFileId is null) return Results.Problem("The file is no longer in the library", statusCode: StatusCodes.Status409Conflict);
        var fileId = job.MovieFileId;
        var episodeFileId = job.EpisodeFileId;
        if (await db.TranscodeJobs.AnyAsync(j => (fileId != null ? j.MovieFileId == fileId : j.EpisodeFileId == episodeFileId)
                                                 && (j.Status == TranscodeJobStatus.Queued || j.Status == TranscodeJobStatus.Running), ct))
            return Results.Problem("The file is already queued", statusCode: StatusCodes.Status409Conflict);

        job.Status = TranscodeJobStatus.Queued;
        job.Trigger = job.Trigger is TranscodeTrigger.Forced or TranscodeTrigger.Custom ? job.Trigger : TranscodeTrigger.Manual;
        job.OwnerId = MediaSubscriptions.GetUserId(http.User);
        job.Queued = time.GetUtcNow();
        job.Position = await TranscodeQueueOrder.LastPositionAsync(db, ct) + TranscodeQueueOrder.Gap;
        job.Started = job.Finished = null;
        job.OutputSize = null;
        job.EncodeSeconds = null;
        job.DurationSeconds = null;
        job.Message = null;
        await db.SaveChangesAsync(ct);
        worker.Wake();
        await events.PublishAsync(TranscodeEvents.QueueUpdated, null, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> MoveJobAsync(int id, TranscodeMoveRequest req, KrakarrDbContext db, Krakarr.Core.Events.IEventHub events, CancellationToken ct)
    {
        if ((req.BeforeId is null) == (req.AfterId is null))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["beforeId"] = ["Give either beforeId or afterId"] });
        switch (await TranscodeQueueOrder.MoveAsync(db, id, req, ct))
        {
            case TranscodeQueueOrder.MoveResult.NotFound: return Results.NotFound();
            case TranscodeQueueOrder.MoveResult.NotQueued: return Results.Problem("Only waiting jobs can be moved", statusCode: StatusCodes.Status409Conflict);
        }

        await events.PublishAsync(TranscodeEvents.QueueUpdated, null, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ClearFailedAsync(KrakarrDbContext db, Krakarr.Core.Events.IEventHub events, CancellationToken ct)
    {
        var removed = await db.TranscodeJobs.Where(j => j.Status == TranscodeJobStatus.Failed || j.Status == TranscodeJobStatus.Cancelled).ExecuteDeleteAsync(ct);
        await events.PublishAsync(TranscodeEvents.QueueUpdated, null, ct);
        await events.PublishAsync(Krakarr.Core.Events.EventNames.NotificationsUpdated, null, ct);
        return Results.Ok(new { Removed = removed });
    }

    private static async Task<IResult> GetExclusionAsync(int? movieId, int? seriesId, KrakarrDbContext db, CancellationToken ct)
    {
        bool? excluded = null;
        if (movieId is { } m) excluded = await db.Movies.Where(x => x.Id == m).Select(x => (bool?)x.SkipTranscode).FirstOrDefaultAsync(ct);
        else if (seriesId is { } s) excluded = await db.Series.Where(x => x.Id == s).Select(x => (bool?)x.SkipTranscode).FirstOrDefaultAsync(ct);
        return excluded is { } e ? Results.Ok(new TranscodeExclusionDto(movieId, seriesId, e)) : Results.NotFound();
    }

    private static async Task<IResult> SetExclusionAsync(TranscodeExclusionDto req, KrakarrDbContext db, CancellationToken ct)
    {
        int updated;
        if (req.MovieId is { } m) updated = await db.Movies.Where(x => x.Id == m).ExecuteUpdateAsync(u => u.SetProperty(x => x.SkipTranscode, req.Excluded), ct);
        else if (req.SeriesId is { } s) updated = await db.Series.Where(x => x.Id == s).ExecuteUpdateAsync(u => u.SetProperty(x => x.SkipTranscode, req.Excluded), ct);
        else return Results.Problem("movieId or seriesId is required", statusCode: StatusCodes.Status400BadRequest);
        if (updated == 0) return Results.NotFound();
        if (req.Excluded)
        {
            // Excluding a title drops its waiting jobs; a running one finishes (it re-checks the rules first only when it starts).
            var jobs = req.MovieId is { } mm ? db.TranscodeJobs.Where(j => j.MovieId == mm) : db.TranscodeJobs.Where(j => j.SeriesId == req.SeriesId);
            await jobs.Where(j => j.Status == TranscodeJobStatus.Queued).ExecuteDeleteAsync(ct);
        }

        return Results.Ok(req);
    }
}
