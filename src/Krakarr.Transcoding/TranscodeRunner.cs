using System.Diagnostics;
using System.Globalization;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Core.MediaServers;
using Krakarr.Core.Processes;
using Krakarr.Core.Telemetry;
using Krakarr.Data;
using Krakarr.Media.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Transcoding;

/// <summary>
/// The running side of one job, shared by the worker (window end, shutdown, pause) and the runner (the ffmpeg process).
/// </summary>
public sealed class TranscodeJobControl(int jobId) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Process? _process;
    private bool _paused;
    private readonly Lock _gate = new();

    public int JobId => jobId;
    public CancellationToken Token => _cts.Token;

    /// <summary>Stopped to run again later (time window ended, Krakarr stopping), not cancelled by a user.</summary>
    public bool Requeue { get; private set; }

    public void Stop(bool requeue)
    {
        Requeue = requeue;
        _cts.Cancel();
    }

    public void Attach(Process process)
    {
        lock (_gate)
        {
            _process = process;
            if (_paused) ExternalProcess.Suspend(process);
        }
    }

    public void Detach()
    {
        lock (_gate) _process = null;
    }

    public void Pause()
    {
        lock (_gate)
        {
            _paused = true;
            if (_process is { } p) ExternalProcess.Suspend(p);
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            _paused = false;
            if (_process is { } p) ExternalProcess.Resume(p);
        }
    }

    public void Dispose() => _cts.Dispose();
}

/// <summary>
/// Runs one job: re-checks the file against the rules, encodes it to a scratch file (trying each attempt the encoder
/// selection gives, so a failing GPU falls back to software once), verifies the result with ffprobe, then replaces the
/// original atomically and updates the library (size, media info, file name, subtitle sidecars, media servers). A
/// result that doesn't save enough marks the file "not worth it". Progress goes to <see cref="BackgroundTasks"/>.
/// </summary>
public sealed class TranscodeRunner(
    KrakarrDbContext db,
    TranscodeLibrary library,
    ISettingsService settings,
    EncoderDetection detection,
    BackgroundTasks tasks,
    IMediaServerNotifier mediaServers,
    IEventHub eventHub,
    TimeProvider time,
    ILogger<TranscodeRunner> logger)
{
    public const string TaskKind = "transcode";
    private const string TempPrefix = ".krakarr-transcode-";
    private const int MaxProbeBytes = 1024 * 1024;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(2);

    public static string TaskId(int jobId) => $"transcode.{jobId}";

    /// <summary>Whether a file name is one of Krakarr's scratch files.</summary>
    public static bool IsTempFile(string path) => Path.GetFileName(path).StartsWith(TempPrefix, StringComparison.Ordinal);

    public async Task RunAsync(TranscodeJobControl control, CancellationToken ct)
    {
        var job = await db.TranscodeJobs.FirstOrDefaultAsync(j => j.Id == control.JobId, ct);
        if (job is null || job.Status != TranscodeJobStatus.Queued) return;

        // A root span: the worker's loop is not part of any request.
        using var activity = KrakarrTelemetry.ActivitySource.StartActivity("transcode", ActivityKind.Internal, parentContext: default);
        activity?.SetTag("krakarr.transcode.job", job.Id);
        activity?.SetTag("krakarr.transcode.title", job.Title);
        activity?.SetTag("krakarr.transcode.trigger", job.Trigger.ToString().ToLowerInvariant());
        activity?.SetTag(KrakarrTelemetry.MediaTypeTag, job.MovieId is not null ? "movie" : "series");
        KrakarrTelemetry.TranscodeRunning.Add(1);
        var cancel = tasks.Queue(TaskId(job.Id), TaskKind, $"Re-encode {job.Title}", QueueLink(job.Id), job.OwnerId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, control.Token, cancel);
        var token = linked.Token;

        job.Status = TranscodeJobStatus.Running;
        job.Started = time.GetUtcNow();
        job.Message = null;
        await db.SaveChangesAsync(CancellationToken.None);
        await eventHub.PublishAsync(TranscodeEvents.QueueUpdated, null, CancellationToken.None);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            tasks.Stage(TaskId(job.Id), "Checking the file");
            Record(job, await RunCoreAsync(job, control, token));
        }
        catch (OperationCanceledException)
        {
            Stopped(job, control.Requeue, ct.IsCancellationRequested);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            activity.RecordException(ex);
            job.Status = TranscodeJobStatus.Failed;
            job.Message = TranscodeScanner.Truncate(ex.Message, TranscodeJob.MaxMessageLength);
            tasks.Complete(TaskId(job.Id), false, ex.Message, link: HistoryLink(job.Id));
            logger.LogWarning(ex, "Re-encode of {Title} failed", job.Title);
        }
        finally
        {
            control.Detach();
            KrakarrTelemetry.TranscodeRunning.Add(-1);
            await FinishAsync(job, stopwatch.Elapsed, activity);
        }
    }

    /// <summary>Where the job's task links to while it runs: the job in the re-encoding queue.</summary>
    public static string QueueLink(int jobId) => $"/transcoding/queue?job={jobId}";

    /// <summary>Where the job's task links to once it is finished: the job in the re-encoding history.</summary>
    public static string HistoryLink(int jobId) => $"/transcoding/history?job={jobId}";

    private void Record(TranscodeJob job, Outcome outcome)
    {
        job.Status = outcome.Status;
        job.Message = TranscodeScanner.Truncate(outcome.Message, TranscodeJob.MaxMessageLength);
        tasks.Complete(TaskId(job.Id), outcome.Status == TranscodeJobStatus.Succeeded, outcome.Message, link: HistoryLink(job.Id));
        if (outcome.Status == TranscodeJobStatus.Failed) logger.LogWarning("Re-encode of {Title} failed: {Message}", job.Title, outcome.Message);
        else logger.LogInformation("Re-encode of {Title}: {Message}", job.Title, outcome.Message);
    }

    /// <summary>Stopped by the window's end or by Krakarr stopping: run it again later. Cancelled from the UI: done.</summary>
    private void Stopped(TranscodeJob job, bool requeue, bool shuttingDown)
    {
        if (requeue || shuttingDown)
        {
            job.Status = TranscodeJobStatus.Queued;
            job.Started = null;
            job.Message = shuttingDown ? "Stopped when Krakarr stopped; it starts again" : "Stopped at the end of the time window; it starts again in the next one";
            tasks.Finish(TaskId(job.Id));
        }
        else
        {
            job.Status = TranscodeJobStatus.Cancelled;
            job.Message = "Cancelled";
            tasks.Complete(TaskId(job.Id), false, BackgroundTasks.CancelledMessage, cancelled: true, link: HistoryLink(job.Id));
        }
    }

    /// <summary>Cleans up and saves the job's state, whatever happened.</summary>
    private async Task FinishAsync(TranscodeJob job, TimeSpan elapsed, Activity? activity)
    {
        tasks.Finish(TaskId(job.Id));
        DeleteQuietly(job.TempPath);
        job.TempPath = null;
        if (job.Status != TranscodeJobStatus.Queued)
        {
            job.Finished = time.GetUtcNow();
            job.EncodeSeconds = Math.Round(elapsed.TotalSeconds, 1);
        }

        // Not the run's token: the outcome must be saved even while stopping. The statistics go in the same transaction.
        await using (var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None))
        {
            await TranscodeStatsRecorder.AddAsync(db, job, CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        RecordTelemetry(job, elapsed, activity);
        await eventHub.PublishAsync(TranscodeEvents.QueueUpdated, null, CancellationToken.None);
        if (job.Status == TranscodeJobStatus.Failed) await eventHub.PublishAsync(EventNames.NotificationsUpdated, null, CancellationToken.None);
    }

    /// <summary>The job's outcome on its span and in the <c>krakarr.transcode.*</c> metrics.</summary>
    private static void RecordTelemetry(TranscodeJob job, TimeSpan elapsed, Activity? activity)
    {
        var outcome = job.Status == TranscodeJobStatus.Queued ? "requeued" : job.Status.ToString().ToLowerInvariant();
        var saved = job.Status == TranscodeJobStatus.Succeeded && job.OutputSize is { } output && !CustomTranscode.KeepsOriginal(job)
            ? job.SourceSize - output
            : (long?)null;
        if (activity is not null) TagActivity(activity, job, outcome, saved);

        // Low-cardinality tags only: no titles, rules or ids.
        var tags = new TagList
        {
            { KrakarrTelemetry.OutcomeTag, outcome },
            { KrakarrTelemetry.EncoderTag, job.Encoder ?? "none" },
            { KrakarrTelemetry.HardwareTag, job.Hardware },
            { KrakarrTelemetry.CodecTag, job.TargetCodec ?? "none" },
        };
        KrakarrTelemetry.TranscodeJobs.Add(1, tags);
        if (job.Status != TranscodeJobStatus.Queued) KrakarrTelemetry.TranscodeDuration.Record(elapsed.TotalSeconds, tags);
        if (saved is { } bytes)
        {
            var sizeTags = new TagList { { KrakarrTelemetry.EncoderTag, job.Encoder ?? "none" }, { KrakarrTelemetry.HardwareTag, job.Hardware }, { KrakarrTelemetry.CodecTag, job.TargetCodec ?? "none" } };
            KrakarrTelemetry.TranscodeSourceSize.Add(job.SourceSize, sizeTags);
            KrakarrTelemetry.TranscodeSavedSize.Add(Math.Max(0, bytes), sizeTags);
        }
    }

    private static void TagActivity(Activity activity, TranscodeJob job, string outcome, long? saved)
    {
        activity.SetTag("krakarr.transcode.status", job.Status.ToString());
        activity.SetTag(KrakarrTelemetry.OutcomeTag, outcome);
        activity.SetTag("krakarr.transcode.rule", job.RuleName);
        activity.SetTag("krakarr.transcode.source_codec", job.SourceCodec);
        activity.SetTag(KrakarrTelemetry.CodecTag, job.TargetCodec);
        activity.SetTag(KrakarrTelemetry.EncoderTag, job.Encoder);
        activity.SetTag(KrakarrTelemetry.HardwareTag, job.Hardware);
        activity.SetTag("krakarr.transcode.source.size", job.SourceSize);
        if (job.OutputSize is { } size) activity.SetTag("krakarr.transcode.output.size", size);
        if (saved is { } s) activity.SetTag("krakarr.transcode.saved.size", s);
        if (job.DurationSeconds is { } d) activity.SetTag("krakarr.transcode.media.duration", d);
        if (job.Status == TranscodeJobStatus.Failed && activity.Status != ActivityStatusCode.Error) activity.SetStatus(ActivityStatusCode.Error, job.Message);
    }

    private sealed record Outcome(TranscodeJobStatus Status, string Message);

    /// <summary>A job whose checks passed: the file, the rule and encoders that apply, and where the result goes.</summary>
    private sealed class Work
    {
        public required TranscodeJob Job { get; init; }
        public required TranscodeJobControl Control { get; init; }
        public required LibraryFileRow Row { get; init; }
        public required long Size { get; init; }
        public required TranscodeSettings Settings { get; init; }
        public required TranscodeRule Rule { get; init; }
        public required TranscodeCandidate Candidate { get; init; }
        public required EncoderChoice Choice { get; init; }
        public required string Ffmpeg { get; init; }
        public required string Ffprobe { get; init; }
        public string? CopyFormat { get; init; }
        public string Source => Row.FullPath;
        public string Folder => Path.GetDirectoryName(Source)!;
        public OutputContainer Container { get; set; }
        public string Target { get; set; } = "";
        public string ScratchFolder { get; set; } = "";
        public string Scratch { get; set; } = "";
    }

    /// <summary>What every attempt at encoding a file shares.</summary>
    private sealed record EncodeSetup(ProbedFile Original, string? Transfer, HdrMetadata? Hdr, double? Duration, TimeSpan Timeout, string? Device, string? Nice);

    private async Task<Outcome> RunCoreAsync(TranscodeJob job, TranscodeJobControl control, CancellationToken ct)
    {
        Work? work;
        Outcome? stop;
        using (var check = KrakarrTelemetry.ActivitySource.StartActivity("transcode check"))
        {
            (work, stop) = await PrepareAsync(job, control, ct);
            check?.SetTag("krakarr.transcode.rule", job.RuleName);
            if (stop is not null) check?.SetTag("krakarr.transcode.stop", stop.Message);
        }

        if (work is null) return stop!;
        if (Place(work) is { } problem) return problem;
        job.TempPath = work.Scratch;
        await db.SaveChangesAsync(ct);

        var (used, error) = await EncodeAsync(work, ct);
        if (used is null) return new(TranscodeJobStatus.Failed, error ?? "The encode failed");

        var size = work.Size;
        var outputSize = new FileInfo(work.Scratch).Length;
        job.OutputSize = outputSize;
        var saved = TranscodeVerification.SavedPercent(size, outputSize);
        var fellBack = used != work.Choice.Attempts[0] ? $" (fell back to {used.Describe()})" : "";
        if (saved < work.Rule.Action.MinSavingsPercent)
        {
            DeleteQuietly(work.Scratch);
            return new(TranscodeJobStatus.Skipped,
                string.Create(CultureInfo.InvariantCulture, $"Not worth it: saved {saved:0.#} %, {(job.Trigger == TranscodeTrigger.Custom ? "the run" : "the rule")} wants {work.Rule.Action.MinSavingsPercent} %{fellBack}"));
        }

        if (work.Rule.Action.KeepOriginal && used != work.Choice.Attempts[0] && PickCopyTarget(work, used) is { } copyProblem)
        {
            DeleteQuietly(work.Scratch);
            return copyProblem;
        }

        await SwapInAsync(work, outputSize, ct);
        if (work.Rule.Action.KeepOriginal)
        {
            return new(TranscodeJobStatus.Succeeded,
                string.Create(CultureInfo.InvariantCulture, $"Kept both: {Path.GetFileName(work.Target)} ({Bytes(outputSize)}, {saved:0.#} % smaller) with {used.Encoder.Name}{fellBack}"));
        }

        return new(TranscodeJobStatus.Succeeded,
            string.Create(CultureInfo.InvariantCulture, $"Saved {saved:0.#} % ({Bytes(size - outputSize)}) with {used.Encoder.Name}{fellBack}"));
    }

    /// <summary>Checks the file again (it may have changed since it was queued) and finds the rule, encoders and tools.</summary>
    private async Task<(Work? Work, Outcome? Stop)> PrepareAsync(TranscodeJob job, TranscodeJobControl control, CancellationToken ct)
    {
        var row = await library.FileAsync(job, ct);
        if (row is null) return (null, new(TranscodeJobStatus.Cancelled, "The file is no longer in the library"));
        var source = row.FullPath;
        if (!File.Exists(source)) return (null, new(TranscodeJobStatus.Failed, $"{Path.GetFileName(source)} no longer exists"));
        var size = new FileInfo(source).Length;
        job.SourceSize = size;
        job.SourcePath = TranscodeScanner.Truncate(source, TranscodeJob.MaxPathLength);

        var s = await settings.GetAsync<TranscodeSettings>(ct);
        var candidate = TranscodeLibrary.Candidate(row) with { Size = size };
        var match = await MatchAsync(job, candidate, ct);
        if (match is null) return (null, new(TranscodeJobStatus.Failed, "The run's encoding options can't be read"));
        if (match.Rule is not { } rule) return (null, new(TranscodeJobStatus.Cancelled, $"No rule applies any more ({match.Reason})"));
        job.RuleName = rule.Name;
        job.SourceCodec = candidate.Info?.VideoCodec;
        job.TargetCodec = CodecNames.MediaInfo(rule.Action.Codec);
        if (!rule.Action.KeepOriginal && FileLinks.Count(source) > 1)
            return (null, new(TranscodeJobStatus.Cancelled, "The file is hardlinked to a download that may still be seeding"));

        var choice = EncoderSelector.Choose(rule.Action, await detection.GetAsync(s, ct), candidate);
        if (!choice.Possible) return (null, new(TranscodeJobStatus.Failed, choice.Reason!));
        var tools = TranscodeTools.Find(s);
        if (tools.Ffmpeg is not { } ffmpeg) return (null, new(TranscodeJobStatus.Failed, "ffmpeg was not found"));
        if (tools.Ffprobe is not { } ffprobe) return (null, new(TranscodeJobStatus.Failed, "ffprobe was not found: it is needed to check the result"));
        var copyFormat = rule.Action.KeepOriginal ? (await settings.GetAsync<MediaManagementSettings>(ct)).TranscodeCopyFileFormat : null;

        return (new Work
        {
            Job = job, Control = control, Row = row, Size = size, Settings = s, Rule = rule, Candidate = candidate, Choice = choice,
            Ffmpeg = ffmpeg, Ffprobe = ffprobe, CopyFormat = copyFormat,
        }, null);
    }

    /// <summary>
    /// The rule the job encodes with: its own options for a custom run (null when they can't be read), else the saved
    /// rules as they are now.
    /// </summary>
    private async Task<RuleMatch?> MatchAsync(TranscodeJob job, TranscodeCandidate candidate, CancellationToken ct)
    {
        if (job.Trigger == TranscodeTrigger.Custom)
            return CustomTranscode.Parse(job.Options) is { } options && CustomTranscode.Validate(options) is null
                ? TranscodeDecisionEngine.MatchCustom(candidate, CustomTranscode.Rule(options))
                : null;

        var rules = (await settings.GetAsync<TranscodeRuleSet>(ct)).Rules;
        var now = time.GetUtcNow();
        var manual = job.Trigger is TranscodeTrigger.Manual or TranscodeTrigger.Forced;
        if (!manual) candidate = TranscodeLibrary.WithFileAge(candidate, rules, now);
        return TranscodeDecisionEngine.Match(candidate, rules, now, manual, force: job.Trigger == TranscodeTrigger.Forced);
    }

    /// <summary>Picks the result's name and the scratch file, and checks there is room for both; null when all is well.</summary>
    private static Outcome? Place(Work w)
    {
        var source = w.Source;
        var folder = w.Folder;
        w.Container = TranscodeNaming.ContainerFor(source, w.Rule.Action.ForceMkv);
        if (w.Rule.Action.KeepOriginal)
        {
            if (PickCopyTarget(w, w.Choice.Attempts[0]) is { } copyProblem) return copyProblem;
        }
        else
        {
            var target = Path.Combine(folder, TranscodeNaming.FileName(Path.GetFileName(source), w.Rule.Action.Codec, w.Container));
            if (!PathsEqual(target, source) && File.Exists(target))
                target = Path.Combine(folder, Path.GetFileNameWithoutExtension(source) + TranscodeNaming.Extension(w.Container));
            if (!PathsEqual(target, source) && File.Exists(target)) return new(TranscodeJobStatus.Failed, $"{Path.GetFileName(target)} already exists");
            w.Target = target;
        }

        var scratchFolder = string.IsNullOrWhiteSpace(w.Settings.CacheDirectory) ? folder : w.Settings.CacheDirectory;
        Directory.CreateDirectory(scratchFolder);
        w.ScratchFolder = scratchFolder;
        w.Scratch = Path.Combine(scratchFolder, $"{TempPrefix}{w.Job.Id}{TranscodeNaming.Extension(w.Container)}");
        if (FreeSpace(scratchFolder) is { } free && free < w.Size)
            return new(TranscodeJobStatus.Failed, $"Not enough free space in {scratchFolder} ({Bytes(free)} free, the file is {Bytes(w.Size)})");
        if (!PathsEqual(scratchFolder, folder) && FreeSpace(folder) is { } freeHere && freeHere < w.Size)
            return new(TranscodeJobStatus.Failed, $"Not enough free space next to the file to swap it in ({Bytes(freeHere)} free)");
        return null;
    }

    /// <summary>Picks an unused filename next to the original using the configured copy naming format; null on success.</summary>
    private static Outcome? PickCopyTarget(Work w, EncodeAttempt attempt)
    {
        const int maxCopies = 100;
        var source = w.Source;
        var folder = w.Folder;
        for (var n = 1; n <= maxCopies; n++)
        {
            var candidate = Path.Combine(folder,
                TranscodeNaming.CopyFileName(Path.GetFileName(source), w.CopyFormat, w.Rule.Action, attempt.Encoder.Name, attempt.TenBit, w.Container, n));
            if (!PathsEqual(candidate, source) && !File.Exists(candidate))
            {
                w.Target = candidate;
                return null;
            }
        }

        return new(TranscodeJobStatus.Failed, $"Too many re-encoded copies of {Path.GetFileName(source)} already exist");
    }

    /// <summary>Runs the attempts in order until one gives a good result; the attempt used, or the last error.</summary>
    private async Task<(EncodeAttempt? Used, string? Error)> EncodeAsync(Work w, CancellationToken ct)
    {
        tasks.Stage(TaskId(w.Job.Id), "Reading the original");
        ProbedFile? original;
        string? transfer;
        HdrMetadata? hdr;
        using (var probe = KrakarrTelemetry.ActivitySource.StartActivity("transcode probe"))
        {
            original = await ProbeAsync(w.Ffprobe, w.Source, ct);
            if (original is null)
            {
                probe?.SetStatus(ActivityStatusCode.Error, "ffprobe could not read the original");
                return (null, "ffprobe could not read the original");
            }

            transfer = w.Candidate.IsHdr ? FfmpegArguments.TransferFor(w.Candidate.Info?.DynamicRange) : null;
            hdr = transfer is not null ? await HdrAsync(w.Ffprobe, w.Source, ct) : null;
            probe?.SetTag("krakarr.transcode.hdr", transfer);
        }

        var duration = original.DurationSeconds ?? w.Candidate.Info?.DurationSeconds;
        w.Job.DurationSeconds = duration is { } known ? Math.Round(known, 1) : null;
        var timeout = TimeSpan.FromSeconds(Math.Clamp((duration ?? 7200) * 20, 3600, 48 * 3600));
        var nice = w.Settings.LowPriority && !OperatingSystem.IsWindows() ? ExternalProcess.Locate(null, "nice") : null;
        var setup = new EncodeSetup(original, transfer, hdr, duration, timeout, EncoderDetection.RenderNode(w.Settings), nice);

        string? lastError = null;
        foreach (var attempt in w.Choice.Attempts)
        {
            lastError = await TracedAttemptAsync(w, attempt, setup, ct);
            if (lastError is null) return (attempt, null);
            DeleteQuietly(w.Scratch);
            if (attempt != w.Choice.Attempts[^1]) logger.LogWarning("Re-encoding {Title} with {Attempt} failed ({Error}); trying the next way", w.Job.Title, attempt.Describe(), lastError);
        }

        return (null, lastError);
    }

    /// <summary><see cref="AttemptAsync"/> in a span of its own, counted in <c>krakarr.transcode.attempts</c>.</summary>
    private async Task<string?> TracedAttemptAsync(Work w, EncodeAttempt attempt, EncodeSetup setup, CancellationToken ct)
    {
        using var activity = KrakarrTelemetry.ActivitySource.StartActivity("transcode encode");
        activity?.SetTag(KrakarrTelemetry.EncoderTag, attempt.Encoder.Name);
        activity?.SetTag(KrakarrTelemetry.HardwareTag, attempt.Encoder.Hardware);
        activity?.SetTag("krakarr.transcode.hardware_decode", attempt.HardwareDecode);
        activity?.SetTag("krakarr.transcode.ten_bit", attempt.TenBit);
        activity?.SetTag(KrakarrTelemetry.CodecTag, CodecNames.MediaInfo(w.Rule.Action.Codec));
        string outcome = KrakarrTelemetry.Failure;
        try
        {
            var error = await AttemptAsync(w, attempt, setup, ct);
            if (error is null) outcome = KrakarrTelemetry.Success;
            else activity?.SetStatus(ActivityStatusCode.Error, error);
            return error;
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            activity?.SetTag(KrakarrTelemetry.OutcomeTag, outcome);
            KrakarrTelemetry.TranscodeAttempts.Add(1, new TagList
            {
                { KrakarrTelemetry.EncoderTag, attempt.Encoder.Name },
                { KrakarrTelemetry.HardwareTag, attempt.Encoder.Hardware },
                { KrakarrTelemetry.OutcomeTag, outcome },
            });
        }
    }

    /// <summary>Encodes into the scratch file and checks the result; null when it is good, else what went wrong.</summary>
    private async Task<string?> AttemptAsync(Work w, EncodeAttempt attempt, EncodeSetup setup, CancellationToken ct)
    {
        var job = w.Job;
        job.Encoder = attempt.Encoder.Name;
        job.Hardware = attempt.Encoder.Hardware;
        tasks.Stage(TaskId(job.Id), $"Encoding to {CodecNames.Display(w.Rule.Action.Codec)} with {attempt.Describe()}");
        var args = FfmpegArguments.Build(new EncodeRequest(w.Source, w.Scratch, attempt.Encoder, w.Rule.Action, attempt.HardwareDecode, attempt.TenBit,
            setup.Device, attempt.Encoder.Hardware ? 0 : w.Settings.SoftwareThreads, setup.Transfer, setup.Hdr, w.Candidate.Info?.Resolution ?? 1080, w.Container));
        var (exe, arguments) = setup.Nice is null ? (w.Ffmpeg, args) : (setup.Nice, (List<string>)["-n", "10", w.Ffmpeg, .. args]);
        var encodeTime = Stopwatch.StartNew();
        var run = await ExternalProcess.RunAsync(exe, arguments, setup.Timeout, ct,
            onLine: line =>
            {
                if (FfmpegProgress.Percent(line, setup.Duration) is { } percent) tasks.Report(TaskId(job.Id), percent);
            },
            onStarted: w.Control.Attach);
        w.Control.Detach();
        encodeTime.Stop();
        if (!run.Success || !File.Exists(w.Scratch)) return $"{attempt.Encoder.Name}: {run.LastLine}";
        if (setup.Duration is { } length && length > 0 && encodeTime.Elapsed.TotalSeconds > 0)
        {
            var speed = length / encodeTime.Elapsed.TotalSeconds;
            Activity.Current?.SetTag("krakarr.transcode.speed", Math.Round(speed, 2));
            KrakarrTelemetry.TranscodeSpeed.Record(speed, new TagList
            {
                { KrakarrTelemetry.EncoderTag, attempt.Encoder.Name },
                { KrakarrTelemetry.HardwareTag, attempt.Encoder.Hardware },
                { KrakarrTelemetry.CodecTag, CodecNames.MediaInfo(w.Rule.Action.Codec) },
            });
        }

        tasks.Stage(TaskId(job.Id), "Checking the result");
        using var verify = KrakarrTelemetry.ActivitySource.StartActivity("transcode verify");
        var result = await ProbeAsync(w.Ffprobe, w.Scratch, ct);
        var problem = TranscodeVerification.Problem(setup.Original, result, w.Rule.Action.Codec, new FileInfo(w.Scratch).Length,
            attachmentsKept: w.Container == OutputContainer.Matroska);
        if (problem is not null) verify?.SetStatus(ActivityStatusCode.Error, problem);
        return problem;
    }

    /// <summary>Replaces the original with the result (or saves the result alongside it when keeping both), moves subtitle sidecars along and updates the library.</summary>
    private async Task SwapInAsync(Work w, long outputSize, CancellationToken ct)
    {
        var job = w.Job;
        var keepOriginal = w.Rule.Action.KeepOriginal;
        tasks.Stage(TaskId(job.Id), keepOriginal ? "Saving the re-encoded copy" : "Replacing the original");
        using var activity = KrakarrTelemetry.ActivitySource.StartActivity("transcode swap");
        activity?.SetTag("krakarr.transcode.copied", !PathsEqual(w.ScratchFolder, w.Folder));
        activity?.SetTag("krakarr.transcode.renamed", !PathsEqual(w.Target, w.Source));
        activity?.SetTag("krakarr.transcode.keep_original", keepOriginal);
        var scratch = w.Scratch;
        if (!PathsEqual(w.ScratchFolder, w.Folder))
        {
            var local = Path.Combine(w.Folder, $"{TempPrefix}{job.Id}.part{TranscodeNaming.Extension(w.Container)}");
            job.TempPath = local;
            await db.SaveChangesAsync(CancellationToken.None);
            await using (var from = new FileStream(scratch, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous))
            await using (var to = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                await from.CopyToAsync(to, ct);
            }

            DeleteQuietly(scratch);
            scratch = local;
        }

        if (keepOriginal)
        {
            // Never overwrite an existing file when keeping both.
            File.Move(scratch, w.Target, overwrite: false);
            job.TempPath = null;
            mediaServers.PathChanged(w.Folder);
            return;
        }

        // From here on the original is replaced: don't stop half way.
        File.Move(scratch, w.Target, overwrite: true);
        job.TempPath = null;
        if (!PathsEqual(w.Target, w.Source))
        {
            File.Delete(w.Source);
            await MoveSubtitlesAsync(w.Row, w.Source, w.Target);
        }

        await UpdateFileAsync(w.Row, w.Target, outputSize);
        mediaServers.PathChanged(w.Folder);
        await eventHub.PublishAsync(w.Row.IsMovie ? EventNames.MovieUpdated : EventNames.SeriesUpdated, new { Id = w.Row.ItemId }, CancellationToken.None);
    }

    /// <summary>Stores the new name, size and media info on the file row (quality follows the real resolution).</summary>
    private async Task UpdateFileAsync(LibraryFileRow row, string path, long size)
    {
        var summary = MediaInfoSummary.From(await MediaInfoReader.ReadAsync(path, CancellationToken.None));
        ILibraryFile? file = row.IsMovie
            ? await db.MovieFiles.FirstOrDefaultAsync(f => f.Id == row.FileId, CancellationToken.None)
            : await db.EpisodeFiles.FirstOrDefaultAsync(f => f.Id == row.FileId, CancellationToken.None);
        if (file is null) return;
        var relative = Path.GetRelativePath(row.ItemPath, path);
        switch (file)
        {
            case MovieFile mf:
                mf.RelativePath = relative;
                mf.Size = size;
                break;
            case EpisodeFile ef:
                ef.RelativePath = relative;
                ef.Size = size;
                break;
        }

        MediaFileProbe.Apply(file, summary);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Renames subtitle sidecars to the new base name and updates their rows.</summary>
    private async Task MoveSubtitlesAsync(LibraryFileRow row, string oldVideo, string newVideo)
    {
        var oldBase = Path.GetFileNameWithoutExtension(oldVideo);
        var newBase = Path.GetFileNameWithoutExtension(newVideo);
        if (oldBase == newBase) return;
        var rows = row.IsMovie
            ? await db.SubtitleFiles.Where(x => x.MovieFileId == row.FileId).ToListAsync(CancellationToken.None)
            : await db.SubtitleFiles.Where(x => x.EpisodeFileId == row.FileId).ToListAsync(CancellationToken.None);
        foreach (var sidecar in SidecarFiles.SubtitlesFor(oldVideo))
        {
            var renamed = Path.Combine(Path.GetDirectoryName(sidecar)!, newBase + Path.GetFileName(sidecar)[oldBase.Length..]);
            try
            {
                File.Move(sidecar, renamed, overwrite: false);
            }
            catch (IOException ex)
            {
                logger.LogWarning("Could not rename {Subtitle}: {Error}", Path.GetFileName(sidecar), ex.Message);
                continue;
            }

            foreach (var subtitle in rows.Where(x => PathsEqual(x.Path, sidecar))) subtitle.Path = renamed;
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static async Task<ProbedFile?> ProbeAsync(string ffprobe, string path, CancellationToken ct)
    {
        var run = await ExternalProcess.CaptureAsync(ffprobe,
            ["-v", "error", "-print_format", "json", "-show_entries", "format=duration:stream=codec_type,codec_name", "--", path],
            MaxProbeBytes, ProbeTimeout, ct);
        return run.ExitCode == 0 ? ProbedFile.Parse(run.Output) : null;
    }

    private static async Task<HdrMetadata?> HdrAsync(string ffprobe, string path, CancellationToken ct)
    {
        var run = await ExternalProcess.CaptureAsync(ffprobe,
            ["-v", "error", "-select_streams", "v:0", "-read_intervals", "%+#1", "-show_frames", "-show_entries", "frame=side_data_list", "-print_format", "json", "--", path],
            MaxProbeBytes, ProbeTimeout, ct);
        return run.ExitCode == 0 ? HdrMetadata.ParseFfprobe(run.Output) : null;
    }

    private static long? FreeSpace(string folder)
    {
        try
        {
            return new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.#} GB"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0} KB"),
    };

    internal static void DeleteQuietly(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A scratch file still in use: the startup clean-up gets it.
        }
    }
}
