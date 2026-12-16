using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Microsoft.Extensions.Logging;

namespace Krakarr.Transcoding;

/// <summary>A file a scan matched.</summary>
public sealed record TranscodeMatch(
    int? MovieFileId, int? EpisodeFileId, int? MovieId, int? SeriesId, string Title, string FileName,
    string? Codec, int Resolution, string? DynamicRange, long Size, string Rule, string Encoder, bool Hardware);

/// <summary>What a scan found: matches (the first <c>limit</c> of them), and why a single file didn't match.</summary>
public sealed record TranscodeScanResult(int Checked, int Matched, int Queued, IReadOnlyList<TranscodeMatch> Matches, string? Reason);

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
    /// unsaved edits). Manual scans ignore the minimum age and "not worth it" marks.
    /// </summary>
    public async Task<TranscodeScanResult> ScanAsync(
        TranscodeScope scope, bool queue, TranscodeTrigger trigger = TranscodeTrigger.Manual, int? ownerId = null,
        IReadOnlyList<TranscodeRule>? rules = null, int limit = MaxPreview, CancellationToken ct = default)
    {
        var s = await settings.GetAsync<TranscodeSettings>(ct);
        rules ??= (await settings.GetAsync<TranscodeRuleSet>(ct)).Rules;
        var capabilities = await detection.GetAsync(s, ct);
        var manual = trigger == TranscodeTrigger.Manual;
        var now = time.GetUtcNow();
        List<TranscodeMatch> matches = [];
        int checkedCount = 0, matched = 0, queued = 0;
        string? reason = null;

        foreach (var movies in new[] { true, false })
        {
            if (movies ? !scope.Movies : !scope.Episodes) continue;
            var afterId = 0;
            while (true)
            {
                var page = movies ? await library.MoviePageAsync(scope, afterId, ct) : await library.EpisodePageAsync(scope, afterId, ct);
                if (page.Count == 0) break;
                afterId = page[^1].FileId;
                var (skipped, active) = await library.MarksAsync(movies, page.Select(r => r.FileId).ToList(), ct);
                foreach (var row in page)
                {
                    checkedCount++;
                    var candidate = TranscodeLibrary.Candidate(row, skipped.TryGetValue(row.FileId, out var size) ? size : null, active.Contains(row.FileId));
                    var match = TranscodeDecisionEngine.Match(candidate, rules, now, manual);
                    if (match.Rule is not { } rule)
                    {
                        reason ??= match.Reason;
                        continue;
                    }

                    var choice = EncoderSelector.Choose(rule.Action, capabilities, candidate);
                    if (!choice.Possible)
                    {
                        reason ??= choice.Reason;
                        continue;
                    }

                    if (FileLinks.Count(candidate.FullPath) > 1)
                    {
                        reason ??= "The file is hardlinked to a download that may still be seeding";
                        continue;
                    }

                    matched++;
                    var title = await library.TitleAsync(row, ct);
                    var encoder = choice.Attempts[0].Encoder;
                    if (queue)
                    {
                        db.TranscodeJobs.Add(new TranscodeJob
                        {
                            MovieFileId = row.IsMovie ? row.FileId : null,
                            EpisodeFileId = row.IsMovie ? null : row.FileId,
                            MovieId = row.IsMovie ? row.ItemId : null,
                            SeriesId = row.IsMovie ? null : row.ItemId,
                            Title = Truncate(title, TranscodeJob.MaxTitleLength),
                            SourcePath = Truncate(candidate.FullPath, TranscodeJob.MaxPathLength),
                            RuleName = rule.Name,
                            Trigger = trigger,
                            OwnerId = ownerId,
                            Queued = now,
                            SourceCodec = candidate.Info?.VideoCodec,
                            TargetCodec = CodecNames.MediaInfo(rule.Action.Codec),
                            Encoder = encoder.Name,
                            Hardware = encoder.Hardware,
                            SourceSize = row.Size,
                        });
                        queued++;
                    }
                    else if (matches.Count < limit)
                    {
                        matches.Add(new(row.IsMovie ? row.FileId : null, row.IsMovie ? null : row.FileId, row.IsMovie ? row.ItemId : null,
                            row.IsMovie ? null : row.ItemId, title, Path.GetFileName(row.RelativePath), candidate.Info?.VideoCodec,
                            candidate.Info?.Resolution ?? 0, candidate.Info?.DynamicRange, row.Size, rule.Name, encoder.Name, encoder.Hardware));
                    }
                }

                if (queue) await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }
        }

        if (queued > 0)
        {
            logger.LogInformation("Queued {Count} files for re-encoding ({Trigger})", queued, trigger);
            await eventHub.PublishAsync(TranscodeEvents.QueueUpdated, null, ct);
        }

        return new(checkedCount, matched, queued, matches, matched == 0 ? reason : null);
    }

    internal static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

public static class TranscodeEvents
{
    /// <summary>Jobs were queued, started, finished or removed; staff refetch the queue. No payload.</summary>
    public const string QueueUpdated = "transcodeQueueUpdated";
}
