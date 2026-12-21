using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Telemetry;
using Krakarr.Data;
using Microsoft.Extensions.Logging;

namespace Krakarr.Transcoding;

/// <summary>A file a scan matched.</summary>
public sealed record TranscodeMatch(
    int? MovieFileId, int? EpisodeFileId, int? MovieId, int? SeriesId, string Title, string FileName,
    string? Codec, int Resolution, string? DynamicRange, long Size, string Rule, string Encoder, bool Hardware);

/// <summary>
/// What a scan found: matches (the first <c>limit</c> of them), and why a single file didn't match. <paramref name="CanForce"/>:
/// nothing matched, but forcing (<see cref="TranscodeTrigger.Forced"/>) would pick at least one file.
/// </summary>
public sealed record TranscodeScanResult(int Checked, int Matched, int Queued, IReadOnlyList<TranscodeMatch> Matches, string? Reason, bool CanForce = false);

/// <summary>
/// Looks for library files the rules match, either to list them (preview) or to queue them. Reads the library in slim
/// pages and clears the change tracker between them. Files are only queued when an encoder that works here can do the
/// job, so the queue never fills with jobs bound to fail.
/// </summary>
public sealed class TranscodeScanner(
    KrakarrDbContext db,
    TranscodeLibrary library,
    ISettingsService settings,
    EncoderDetection detection,
    IEventHub eventHub,
    TimeProvider time,
    ILogger<TranscodeScanner> logger)
{
    public const int MaxPreview = 200;

    /// <summary>
    /// Checks the files in <paramref name="scope"/>. With <paramref name="queue"/> the matches become jobs; otherwise
    /// up to <paramref name="limit"/> of them are listed. <paramref name="rules"/> overrides the saved rules (preview of
    /// unsaved edits). Manual scans ignore the minimum age and "not worth it" marks; forced ones (<see cref="TranscodeTrigger.Forced"/>)
    /// fall back to the first rule that encodes to another codec when none matches. <paramref name="options"/> (by hand
    /// only) encodes every file in scope with those options instead of the rules (<see cref="TranscodeTrigger.Custom"/>).
    /// </summary>
    public async Task<TranscodeScanResult> ScanAsync(
        TranscodeScope scope, bool queue, TranscodeTrigger trigger = TranscodeTrigger.Manual, int? ownerId = null,
        IReadOnlyList<TranscodeRule>? rules = null, int limit = MaxPreview, TranscodeAction? options = null, CancellationToken ct = default)
    {
        if (options is not null)
        {
            trigger = TranscodeTrigger.Custom;
            rules = [CustomTranscode.Rule(options)];
        }

        using var activity = queue ? KrakarrTelemetry.ActivitySource.StartActivity("transcode scan") : null;
        activity?.SetTag("krakarr.transcode.trigger", trigger.ToString().ToLowerInvariant());
        var s = await settings.GetAsync<TranscodeSettings>(ct);
        rules ??= (await settings.GetAsync<TranscodeRuleSet>(ct)).Rules;
        var run = new ScanRun(scope, queue, trigger, ownerId, rules, limit, await detection.GetAsync(s, ct), time.GetUtcNow())
        {
            Options = options is null ? null : CustomTranscode.Serialize(options),
        };

        if (scope.Movies) await ScanFilesAsync(run, movies: true, ct);
        if (scope.Episodes) await ScanFilesAsync(run, movies: false, ct);

        activity?.SetTag("krakarr.transcode.checked", run.Checked);
        activity?.SetTag("krakarr.transcode.matched", run.Matched);
        activity?.SetTag("krakarr.transcode.queued", run.Queued);
        if (run.Queued > 0)
        {
            logger.LogInformation("Queued {Count} files for re-encoding ({Trigger})", run.Queued, trigger);
            await eventHub.PublishAsync(TranscodeEvents.QueueUpdated, null, ct);
        }

        return new(run.Checked, run.Matched, run.Queued, run.Matches, run.Matched == 0 ? run.Reason : null, run.Matched == 0 && run.CanForce);
    }

    /// <summary>Walks the movie or episode files page by page, clearing the change tracker between pages.</summary>
    private async Task ScanFilesAsync(ScanRun run, bool movies, CancellationToken ct)
    {
        var page = await PageAsync(run.Scope, movies, 0, ct);
        while (page.Count > 0)
        {
            var (skipped, active) = await library.MarksAsync(movies, page.Select(r => r.FileId).ToList(), ct);
            foreach (var row in page)
                await ConsiderAsync(run, row, skipped.TryGetValue(row.FileId, out var size) ? size : null, active.Contains(row.FileId), ct);

            if (run.Queue) await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            page = await PageAsync(run.Scope, movies, page[^1].FileId, ct);
        }
    }

    private Task<List<LibraryFileRow>> PageAsync(TranscodeScope scope, bool movies, int afterId, CancellationToken ct) =>
        movies ? library.MoviePageAsync(scope, afterId, ct) : library.EpisodePageAsync(scope, afterId, ct);

    /// <summary>Checks one file against the rules and, when it matches and can be encoded, queues or lists it.</summary>
    private async Task ConsiderAsync(ScanRun run, LibraryFileRow row, long? skippedAtSize, bool active, CancellationToken ct)
    {
        run.Checked++;
        var candidate = TranscodeLibrary.Candidate(row, skippedAtSize, active);
        if (!run.Manual) candidate = TranscodeLibrary.WithFileAge(candidate, run.Rules, run.Now);
        var match = run.Options is not null
            ? TranscodeDecisionEngine.MatchCustom(candidate, run.Rules[0])
            : TranscodeDecisionEngine.Match(candidate, run.Rules, run.Now, run.Manual, run.Force);
        if (match.Rule is not { } rule)
        {
            run.Reason ??= match.Reason;
            // Only manual scans offer forcing (the library scan never forces), and one file that could be forced is enough.
            if (run.Manual && !run.CanForce && match.Fallback is { } fallback && Blocker(fallback, candidate, run.Capabilities, out _) is null)
                run.CanForce = true;
            return;
        }

        if (Blocker(rule, candidate, run.Capabilities, out var choice) is { } blocker)
        {
            run.Reason ??= blocker;
            return;
        }

        run.Matched++;
        if (!run.Queue && run.Matches.Count >= run.Limit) return;

        var title = await library.TitleAsync(row, ct);
        var encoder = choice.Attempts[0].Encoder;
        if (run.Queue)
        {
            run.Position = (run.Position ?? await TranscodeQueueOrder.LastPositionAsync(db, ct)) + TranscodeQueueOrder.Gap;
            db.TranscodeJobs.Add(NewJob(run, row, candidate, rule, encoder, title));
            run.Queued++;
        }
        else
        {
            run.Matches.Add(NewMatch(row, candidate, rule, encoder, title));
        }
    }

    /// <summary>Why <paramref name="rule"/> can't encode the file here (no working encoder, hardlinked when replacing), or null when it can.</summary>
    private static string? Blocker(TranscodeRule rule, TranscodeCandidate candidate, TranscodeCapabilities capabilities, out EncoderChoice choice)
    {
        choice = EncoderSelector.Choose(rule.Action, capabilities, candidate);
        if (!choice.Possible) return choice.Reason;
        return !rule.Action.KeepOriginal && FileLinks.Count(candidate.FullPath) > 1
            ? "The file is hardlinked to a download that may still be seeding"
            : null;
    }

    private static TranscodeMatch NewMatch(
        LibraryFileRow row, TranscodeCandidate candidate, TranscodeRule rule, EncoderDefinition encoder, string title) => new(
        row.IsMovie ? row.FileId : null, row.IsMovie ? null : row.FileId, row.IsMovie ? row.ItemId : null,
        row.IsMovie ? null : row.ItemId, title, Path.GetFileName(row.RelativePath), candidate.Info?.VideoCodec,
        candidate.Info?.Resolution ?? 0, candidate.Info?.DynamicRange, row.Size, rule.Name, encoder.Name, encoder.Hardware);

    private static TranscodeJob NewJob(
        ScanRun run, LibraryFileRow row, TranscodeCandidate candidate, TranscodeRule rule, EncoderDefinition encoder, string title) => new()
    {
        MovieFileId = row.IsMovie ? row.FileId : null,
        EpisodeFileId = row.IsMovie ? null : row.FileId,
        MovieId = row.IsMovie ? row.ItemId : null,
        SeriesId = row.IsMovie ? null : row.ItemId,
        Title = Truncate(title, TranscodeJob.MaxTitleLength),
        SourcePath = Truncate(candidate.FullPath, TranscodeJob.MaxPathLength),
        RuleName = rule.Name,
        Trigger = run.Trigger,
        Options = run.Options,
        OwnerId = run.OwnerId,
        Queued = run.Now,
        Position = run.Position ?? 0,
        SourceCodec = candidate.Info?.VideoCodec,
        TargetCodec = CodecNames.MediaInfo(rule.Action.Codec),
        Encoder = encoder.Name,
        Hardware = encoder.Hardware,
        SourceSize = row.Size,
    };

    /// <summary>The inputs and running totals of one scan.</summary>
    private sealed class ScanRun(
        TranscodeScope scope, bool queue, TranscodeTrigger trigger, int? ownerId, IReadOnlyList<TranscodeRule> rules, int limit,
        TranscodeCapabilities capabilities, DateTimeOffset now)
    {
        public TranscodeScope Scope { get; } = scope;
        public bool Queue { get; } = queue;
        public TranscodeTrigger Trigger { get; } = trigger;
        public bool Manual => Trigger is TranscodeTrigger.Manual or TranscodeTrigger.Forced or TranscodeTrigger.Custom;
        public bool Force => Trigger == TranscodeTrigger.Forced;
        public int? OwnerId { get; } = ownerId;
        public IReadOnlyList<TranscodeRule> Rules { get; } = rules;
        /// <summary>A custom run's options as stored on its jobs (its one rule is <see cref="Rules"/>[0]); null otherwise.</summary>
        public string? Options { get; init; }
        public int Limit { get; } = limit;
        public TranscodeCapabilities Capabilities { get; } = capabilities;
        public DateTimeOffset Now { get; } = now;
        public int Checked { get; set; }
        public int Matched { get; set; }
        public int Queued { get; set; }
        /// <summary>Queue position of the last job this scan queued, read from the queue at its first.</summary>
        public long? Position { get; set; }
        public List<TranscodeMatch> Matches { get; } = [];
        public string? Reason { get; set; }
        public bool CanForce { get; set; }
    }

    internal static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

public static class TranscodeEvents
{
    /// <summary>Jobs were queued, started, finished or removed; staff refetch the queue. No payload.</summary>
    public const string QueueUpdated = "transcodeQueueUpdated";

    /// <summary>
    /// A running job moved to a new stage or got further (<see cref="TranscodeProgressDto"/>); staff update the queue in
    /// place. Sent to all staff, whoever queued the job, as often as the job's background task reports.
    /// </summary>
    public const string Progress = "transcodeProgress";
}
