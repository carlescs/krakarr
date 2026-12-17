namespace Krakarr.Core.Domain;

public enum TranscodeJobStatus
{
    Queued = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    /// <summary>
    /// Encoded, but the result didn't save enough space, or the file can't be re-encoded safely (hardlinked to a
    /// download). Marks the file so scans don't queue it again while it keeps the same size.
    /// </summary>
    Skipped = 4,
    Cancelled = 5,
}

/// <summary>What queued a re-encode.</summary>
public enum TranscodeTrigger
{
    Manual = 0,
    Scan = 1,
    Import = 2,
    /// <summary>By hand, ignoring the rules' conditions: the first enabled rule that encodes to another codec is used.</summary>
    Forced = 3,
}

/// <summary>
/// One re-encode of a library file: a waiting or running job of the persistent queue, then its history (before and
/// after codec and size, encoder used). A file has at most one waiting or running job.
/// </summary>
public class TranscodeJob
{
    public const int MaxTitleLength = 300;
    public const int MaxPathLength = 1024;
    public const int MaxRuleLength = 100;
    public const int MaxCodecLength = 24;
    public const int MaxEncoderLength = 32;
    public const int MaxMessageLength = 1000;

    public int Id { get; set; }
    public int? MovieFileId { get; set; }
    public int? EpisodeFileId { get; set; }
    /// <summary>The movie or series the file belongs to, for links; kept when the file goes.</summary>
    public int? MovieId { get; set; }
    public int? SeriesId { get; set; }
    /// <summary>What the UI calls it, e.g. "Dune (2021)" or "Severance S01E03".</summary>
    public required string Title { get; set; }
    /// <summary>Absolute path of the file when it was queued.</summary>
    public required string SourcePath { get; set; }
    /// <summary>Name of the rule that matched; manual jobs use it too.</summary>
    public string? RuleName { get; set; }
    public TranscodeJobStatus Status { get; set; } = TranscodeJobStatus.Queued;
    public TranscodeTrigger Trigger { get; set; }
    /// <summary>
    /// Where a waiting job stands in the queue: jobs run in order of position, then id. New and retried jobs go to the
    /// end; moving a job in the UI puts it between its new neighbours (see <c>TranscodeQueueOrder</c>).
    /// </summary>
    public long Position { get; set; }
    /// <summary>The user who queued it by hand (only they see it in the tasks menu; the re-encoding queue shows it to all staff), null for automatic jobs.</summary>
    public int? OwnerId { get; set; }
    public DateTimeOffset Queued { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    /// <summary>Video codec before ("AVC") and the target ("HEVC", "AV1").</summary>
    public string? SourceCodec { get; set; }
    public string? TargetCodec { get; set; }
    /// <summary>The ffmpeg encoder that produced the result (or was last tried), e.g. "hevc_vaapi" or "libx265".</summary>
    public string? Encoder { get; set; }
    public bool Hardware { get; set; }
    public long SourceSize { get; set; }
    public long? OutputSize { get; set; }
    /// <summary>Seconds the encode took.</summary>
    public double? EncodeSeconds { get; set; }
    /// <summary>Length of the video in seconds, as ffprobe read it; with <see cref="EncodeSeconds"/> it gives the encode speed.</summary>
    public double? DurationSeconds { get; set; }
    /// <summary>Why it failed or was skipped, or a note on the outcome (e.g. "Fell back to software").</summary>
    public string? Message { get; set; }
    /// <summary>The scratch file being written while it runs, deleted on failure and at startup.</summary>
    public string? TempPath { get; set; }

    public bool IsActive => Status is TranscodeJobStatus.Queued or TranscodeJobStatus.Running;
}
