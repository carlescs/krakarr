using System.Globalization;
using System.Text.Json.Serialization;
using Krakarr.Core.Configuration;

namespace Krakarr.Transcoding;

/// <summary>
/// Re-encoding library files (rules are in <see cref="TranscodeRuleSet"/>). Off by default. Admins set these: the tool
/// paths and the cache directory decide what runs and where it writes.
/// </summary>
public sealed record TranscodeSettings : ISettingsSection
{
    public static string SectionKey => "transcoding";

    public const int MaxWorkers = 4;

    public bool Enabled { get; init; }
    /// <summary>ffmpeg to encode with (e.g. jellyfin-ffmpeg); empty = "ffmpeg" on PATH.</summary>
    public string? FfmpegPath { get; init; }
    /// <summary>ffprobe to verify results with; empty = next to <see cref="FfmpegPath"/>, then PATH.</summary>
    public string? FfprobePath { get; init; }
    /// <summary>
    /// Where encodes are written before they replace the original. Empty = next to the file being encoded, so the swap is
    /// a rename on the same filesystem.
    /// </summary>
    public string? CacheDirectory { get; init; }
    /// <summary>VAAPI/QSV render node, e.g. /dev/dri/renderD129; empty = the first one found.</summary>
    public string? HardwareDevice { get; init; }
    /// <summary>Encodes running at once.</summary>
    public int Workers { get; init; } = 1;
    /// <summary>Threads a software encode may use; 0 = ffmpeg decides (every core).</summary>
    public int SoftwareThreads { get; init; }
    /// <summary>Run ffmpeg at a lower CPU priority (nice), so the rest of the server stays responsive.</summary>
    public bool LowPriority { get; init; } = true;
    /// <summary>Only encode between these times ("HH:mm", server time); both empty = any time. A job still running at the end is stopped and queued again.</summary>
    public string? WindowStart { get; init; }
    public string? WindowEnd { get; init; }
    /// <summary>Hours between scheduled library scans; 0 = only by hand.</summary>
    public int ScanIntervalHours { get; init; }
    /// <summary>Check files right after they are imported.</summary>
    public bool AfterImport { get; init; }

    [JsonIgnore]
    public TimeSpan? ScanInterval => ScanIntervalHours > 0 ? TimeSpan.FromHours(ScanIntervalHours) : null;

    [JsonIgnore]
    public int WorkerCount => Math.Clamp(Workers, 1, MaxWorkers);

    /// <summary>Whether <paramref name="now"/> (local time of day) is inside the window; true without one.</summary>
    public bool InWindow(TimeOnly now)
    {
        if (ParseTime(WindowStart) is not { } start || ParseTime(WindowEnd) is not { } end || start == end) return true;
        return start < end ? now >= start && now < end : now >= start || now < end;
    }

    /// <summary>"HH:mm" (or "H:mm", "HH:mm:ss") as a time of day; null when empty or invalid.</summary>
    public static TimeOnly? ParseTime(string? value) =>
        !string.IsNullOrWhiteSpace(value) && TimeOnly.TryParseExact(value.Trim(), ["H:mm", "HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t
            : null;

    /// <summary>What's wrong with the values, or null.</summary>
    public string? Validate()
    {
        if (Workers is < 1 or > MaxWorkers) return $"Workers must be between 1 and {MaxWorkers}";
        if (SoftwareThreads is < 0 or > 256) return "Software threads must be between 0 and 256";
        if (ScanIntervalHours is < 0 or > 24 * 365) return "The scan interval must be between 0 and 8760 hours";
        if (!string.IsNullOrWhiteSpace(WindowStart) && ParseTime(WindowStart) is null) return "The window start must look like 01:00";
        if (!string.IsNullOrWhiteSpace(WindowEnd) && ParseTime(WindowEnd) is null) return "The window end must look like 07:00";
        if (string.IsNullOrWhiteSpace(WindowStart) != string.IsNullOrWhiteSpace(WindowEnd)) return "Set both ends of the time window, or neither";
        foreach (var (name, path) in new[] { ("ffmpeg", FfmpegPath), ("ffprobe", FfprobePath), ("The cache directory", CacheDirectory), ("The hardware device", HardwareDevice) })
            if (!string.IsNullOrWhiteSpace(path) && !Path.IsPathFullyQualified(path)) return $"{name} path must be absolute";
        return null;
    }
}
