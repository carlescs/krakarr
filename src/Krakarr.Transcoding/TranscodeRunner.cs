using System.Diagnostics;
using System.Globalization;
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

        using var activity = KrakarrTelemetry.ActivitySource.StartActivity("transcode");
        activity?.SetTag("krakarr.transcode.job", job.Id);
        var link = job.MovieId is { } m ? $"/movies/{m}" : job.SeriesId is { } s ? $"/series/{s}" : "/transcoding";
        var cancel = tasks.Queue(TaskId(job.Id), TaskKind, $"Re-encode {job.Title}", link, job.OwnerId);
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
            var outcome = await RunCoreAsync(job, control, token);
            job.Status = outcome.Status;
            job.Message = TranscodeScanner.Truncate(outcome.Message, TranscodeJob.MaxMessageLength);
            tasks.Complete(TaskId(job.Id), outcome.Status == TranscodeJobStatus.Succeeded, outcome.Message);
            if (outcome.Status == TranscodeJobStatus.Failed) logger.LogWarning("Re-encode of {Title} failed: {Message}", job.Title, outcome.Message);
            else logger.LogInformation("Re-encode of {Title}: {Message}", job.Title, outcome.Message);
        }
        catch (OperationCanceledException)
        {
            // Stopped by the window's end or by Krakarr stopping: run it again later. Cancelled from the UI: done.
            if (control.Requeue || ct.IsCancellationRequested)
            {
                job.Status = TranscodeJobStatus.Queued;
                job.Started = null;
                job.Message = ct.IsCancellationRequested ? "Stopped when Krakarr stopped; it starts again" : "Stopped at the end of the time window; it starts again in the next one";
                tasks.Finish(TaskId(job.Id));
            }
            else
            {
                job.Status = TranscodeJobStatus.Cancelled;
                job.Message = "Cancelled";
                tasks.Complete(TaskId(job.Id), false, BackgroundTasks.CancelledMessage, cancelled: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            job.Status = TranscodeJobStatus.Failed;
            job.Message = TranscodeScanner.Truncate(ex.Message, TranscodeJob.MaxMessageLength);
            tasks.Complete(TaskId(job.Id), false, ex.Message);
            logger.LogWarning(ex, "Re-encode of {Title} failed", job.Title);
        }
        finally
        {
            tasks.Finish(TaskId(job.Id));
            control.Detach();
            DeleteQuietly(job.TempPath);
            job.TempPath = null;
            if (job.Status != TranscodeJobStatus.Queued)
            {
                job.Finished = time.GetUtcNow();
                job.EncodeSeconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 1);
            }

            // Not the run's token: the outcome must be saved even while stopping.
            await db.SaveChangesAsync(CancellationToken.None);
            activity?.SetTag("krakarr.transcode.status", job.Status.ToString());
            await eventHub.PublishAsync(TranscodeEvents.QueueUpdated, null, CancellationToken.None);
            if (job.Status == TranscodeJobStatus.Failed) await eventHub.PublishAsync(EventNames.NotificationsUpdated, null, CancellationToken.None);
        }
    }

    private sealed record Outcome(TranscodeJobStatus Status, string Message);

    private async Task<Outcome> RunCoreAsync(TranscodeJob job, TranscodeJobControl control, CancellationToken ct)
    {
        var row = await library.FileAsync(job, ct);
        if (row is null) return new(TranscodeJobStatus.Cancelled, "The file is no longer in the library");
        var source = row.FullPath;
        if (!File.Exists(source)) return new(TranscodeJobStatus.Failed, $"{Path.GetFileName(source)} no longer exists");
        var size = new FileInfo(source).Length;
        job.SourceSize = size;
        job.SourcePath = TranscodeScanner.Truncate(source, TranscodeJob.MaxPathLength);

        var s = await settings.GetAsync<TranscodeSettings>(ct);
        var rules = (await settings.GetAsync<TranscodeRuleSet>(ct)).Rules;
        var candidate = TranscodeLibrary.Candidate(row) with { Size = size };
        var match = TranscodeDecisionEngine.Match(candidate, rules, time.GetUtcNow(), manual: job.Trigger == TranscodeTrigger.Manual);
        if (match.Rule is not { } rule) return new(TranscodeJobStatus.Cancelled, $"No rule applies any more ({match.Reason})");
        job.RuleName = rule.Name;
        job.SourceCodec = candidate.Info?.VideoCodec;
        job.TargetCodec = CodecNames.MediaInfo(rule.Action.Codec);
        if (FileLinks.Count(source) > 1) return new(TranscodeJobStatus.Cancelled, "The file is hardlinked to a download that may still be seeding");

        var capabilities = await detection.GetAsync(s, ct);
        var choice = EncoderSelector.Choose(rule.Action, capabilities, candidate);
        if (!choice.Possible) return new(TranscodeJobStatus.Failed, choice.Reason!);
        var tools = TranscodeTools.Find(s);
        if (tools.Ffmpeg is not { } ffmpeg) return new(TranscodeJobStatus.Failed, "ffmpeg was not found");
        if (tools.Ffprobe is not { } ffprobe) return new(TranscodeJobStatus.Failed, "ffprobe was not found: it is needed to check the result");

        // ---- Where the result goes ----------------------------------------------------------------------------
        var container = TranscodeNaming.ContainerFor(source, rule.Action.ForceMkv);
        var folder = Path.GetDirectoryName(source)!;
        var target = Path.Combine(folder, TranscodeNaming.FileName(Path.GetFileName(source), rule.Action.Codec, container));
        if (!PathsEqual(target, source) && File.Exists(target))
            target = Path.Combine(folder, Path.GetFileNameWithoutExtension(source) + TranscodeNaming.Extension(container));
        if (!PathsEqual(target, source) && File.Exists(target)) return new(TranscodeJobStatus.Failed, $"{Path.GetFileName(target)} already exists");

        var scratchFolder = string.IsNullOrWhiteSpace(s.CacheDirectory) ? folder : s.CacheDirectory;
        Directory.CreateDirectory(scratchFolder);
        var scratch = Path.Combine(scratchFolder, $"{TempPrefix}{job.Id}{TranscodeNaming.Extension(container)}");
        if (FreeSpace(scratchFolder) is { } free && free < size)
            return new(TranscodeJobStatus.Failed, $"Not enough free space in {scratchFolder} ({Bytes(free)} free, the file is {Bytes(size)})");
        if (!PathsEqual(scratchFolder, folder) && FreeSpace(folder) is { } freeHere && freeHere < size)
            return new(TranscodeJobStatus.Failed, $"Not enough free space next to the file to swap it in ({Bytes(freeHere)} free)");
        job.TempPath = scratch;
        await db.SaveChangesAsync(ct);

        // ---- Encode --------------------------------------------------------------------------------------------
        tasks.Stage(TaskId(job.Id), "Reading the original");
        var original = await ProbeAsync(ffprobe, source, ct);
        if (original is null) return new(TranscodeJobStatus.Failed, "ffprobe could not read the original");
        var transfer = candidate.IsHdr ? FfmpegArguments.TransferFor(candidate.Info?.DynamicRange) : null;
        var hdr = transfer is not null ? await HdrAsync(ffprobe, source, ct) : null;
        var duration = original.DurationSeconds ?? candidate.Info?.DurationSeconds;
        var timeout = TimeSpan.FromSeconds(Math.Clamp((duration ?? 7200) * 20, 3600, 48 * 3600));
        var device = EncoderDetection.RenderNode(s);
        var nice = s.LowPriority && !OperatingSystem.IsWindows() ? ExternalProcess.Locate(null, "nice") : null;

        string? lastError = null;
        EncodeAttempt? used = null;
        foreach (var attempt in choice.Attempts)
        {
            job.Encoder = attempt.Encoder.Name;
            job.Hardware = attempt.Encoder.Hardware;
            tasks.Stage(TaskId(job.Id), $"Encoding to {CodecNames.Display(rule.Action.Codec)} with {attempt.Describe()}");
            var args = FfmpegArguments.Build(new EncodeRequest(source, scratch, attempt.Encoder, rule.Action, attempt.HardwareDecode, attempt.TenBit,
                device, attempt.Encoder.Hardware ? 0 : s.SoftwareThreads, transfer, hdr, candidate.Info?.Resolution ?? 1080, container));
            var (exe, arguments) = nice is null ? (ffmpeg, args) : (nice, (List<string>)["-n", "10", ffmpeg, .. args]);
            var run = await ExternalProcess.RunAsync(exe, arguments, timeout, ct,
                onLine: line =>
                {
                    if (FfmpegProgress.Percent(line, duration) is { } percent) tasks.Report(TaskId(job.Id), percent);
                },
                onStarted: control.Attach);
            control.Detach();

            if (run.Success && File.Exists(scratch))
            {
                tasks.Stage(TaskId(job.Id), "Checking the result");
                var result = await ProbeAsync(ffprobe, scratch, ct);
                var problem = TranscodeVerification.Problem(original, result, rule.Action.Codec, new FileInfo(scratch).Length,
                    attachmentsKept: container == OutputContainer.Matroska);
                if (problem is null)
                {
                    used = attempt;
                    break;
                }

                lastError = problem;
            }
            else
            {
                lastError = $"{attempt.Encoder.Name}: {run.LastLine}";
            }

            DeleteQuietly(scratch);
            if (attempt != choice.Attempts[^1]) logger.LogWarning("Re-encoding {Title} with {Attempt} failed ({Error}); trying the next way", job.Title, attempt.Describe(), lastError);
        }

        if (used is null) return new(TranscodeJobStatus.Failed, lastError ?? "The encode failed");

        var outputSize = new FileInfo(scratch).Length;
        job.OutputSize = outputSize;
        var saved = TranscodeVerification.SavedPercent(size, outputSize);
        var fellBack = used != choice.Attempts[0] ? $" (fell back to {used.Describe()})" : "";
        if (saved < rule.Action.MinSavingsPercent)
        {
            DeleteQuietly(scratch);
            return new(TranscodeJobStatus.Skipped,
                string.Create(CultureInfo.InvariantCulture, $"Not worth it: saved {saved:0.#} %, the rule wants {rule.Action.MinSavingsPercent} %{fellBack}"));
        }

        // ---- Swap it in ----------------------------------------------------------------------------------------
        tasks.Stage(TaskId(job.Id), "Replacing the original");
        if (!PathsEqual(scratchFolder, folder))
        {
            var local = Path.Combine(folder, $"{TempPrefix}{job.Id}.part{TranscodeNaming.Extension(container)}");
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

        // From here on the original is replaced: don't stop half way.
        File.Move(scratch, target, overwrite: true);
        job.TempPath = null;
        if (!PathsEqual(target, source))
        {
            File.Delete(source);
            await MoveSubtitlesAsync(row, source, target);
        }

        await UpdateFileAsync(row, target, outputSize);
        mediaServers.PathChanged(folder);
        await eventHub.PublishAsync(row.IsMovie ? EventNames.MovieUpdated : EventNames.SeriesUpdated, new { Id = row.ItemId }, CancellationToken.None);
        return new(TranscodeJobStatus.Succeeded,
            string.Create(CultureInfo.InvariantCulture, $"Saved {saved:0.#} % ({Bytes(size - outputSize)}) with {used.Encoder.Name}{fellBack}"));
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
