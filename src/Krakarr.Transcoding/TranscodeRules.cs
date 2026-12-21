using System.Text.Json;
using System.Text.Json.Serialization;
using Krakarr.Core.Configuration;

namespace Krakarr.Transcoding;

/// <summary>Codecs a rule can encode to. More can be added later (VVC…).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TargetCodec>))]
public enum TargetCodec
{
    Hevc = 0,
    Av1 = 1,
}

[JsonConverter(typeof(JsonStringEnumConverter<EncoderPreference>))]
public enum EncoderPreference
{
    /// <summary>A working hardware encoder first, then software.</summary>
    Auto = 0,
    HardwareOnly = 1,
    SoftwareOnly = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<EncodeSpeed>))]
public enum EncodeSpeed
{
    Fast = 0,
    Balanced = 1,
    /// <summary>Smallest files, slowest encode.</summary>
    Slow = 2,
}

/// <summary>Dynamic range classes a rule can be limited to (<see cref="Krakarr.Media.Files.DynamicRange"/> grouped).</summary>
public static class RangeClass
{
    public const string Sdr = "SDR";
    public const string Hdr10 = "HDR10";
    public const string Hdr10Plus = "HDR10+";
    public const string Hlg = "HLG";
    /// <summary>Any Dolby Vision file: its RPU (profile 7/8) is lost when re-encoded.</summary>
    public const string DolbyVision = "DV";

    public static readonly string[] All = [Sdr, Hdr10, Hdr10Plus, Hlg, DolbyVision];
}

/// <summary>
/// What a file must be for a rule to apply. Every condition is optional (empty or null = any) and they all must hold.
/// Codecs are the names media info uses ("AVC", "HEVC", "MPEG-2", "VC-1", "MPEG-4", "AV1"…).
/// </summary>
public sealed record TranscodeConditions
{
    /// <summary>Only files in one of these codecs.</summary>
    public List<string> Codecs { get; init; } = [];
    /// <summary>Never files in these codecs.</summary>
    public List<string> ExcludeCodecs { get; init; } = [];
    /// <summary>Resolution classes (480, 720, 1080, 2160) the file's must be within.</summary>
    public int? MinResolution { get; init; }
    public int? MaxResolution { get; init; }
    /// <summary>Skip files whose overall bitrate is already below this (Mbit/s).</summary>
    public double? MinBitrateMbps { get; init; }
    /// <summary>Skip files smaller than this (MB).</summary>
    public long? MinSizeMb { get; init; }
    /// <summary>Allowed dynamic ranges (<see cref="RangeClass"/>). Default: everything but Dolby Vision.</summary>
    public List<string> DynamicRanges { get; init; } = [RangeClass.Sdr, RangeClass.Hdr10, RangeClass.Hdr10Plus, RangeClass.Hlg];
    /// <summary>Only files of this bit depth (8 or 10).</summary>
    public int? BitDepth { get; init; }
    /// <summary>Only titles in these libraries.</summary>
    public List<int> LibraryIds { get; init; } = [];
    /// <summary>Only titles under one of these root folders (paths, as in Settings → Libraries).</summary>
    public List<string> RootFolders { get; init; } = [];
    /// <summary>Only titles with one of these quality profiles.</summary>
    public List<int> QualityProfileIds { get; init; } = [];
    /// <summary>Only files at least this many days in the library, so a fresh grab that may still be upgraded is left alone.</summary>
    public int MinAgeDays { get; init; }
}

/// <summary>How a matching file is encoded.</summary>
public sealed record TranscodeAction
{
    public TargetCodec Codec { get; init; } = TargetCodec.Hevc;
    public EncoderPreference Preference { get; init; } = EncoderPreference.Auto;
    /// <summary>One ffmpeg encoder to use (e.g. "hevc_vaapi", "libx265"); empty = pick by <see cref="Preference"/>.</summary>
    public string? Encoder { get; init; }
    /// <summary>
    /// Constant quality on the x265 CRF scale (0–51, lower = better; 20–28 is typical). Mapped to each encoder's own scale
    /// (SVT-AV1 CRF, NVENC CQ, VAAPI/QSV QP…). Ignored when <see cref="BitrateKbps"/> is set.
    /// </summary>
    public int Quality { get; init; } = 24;
    /// <summary>Average video bitrate instead of constant quality (kbit/s); null = constant quality.</summary>
    public int? BitrateKbps { get; init; }
    public EncodeSpeed Speed { get; init; } = EncodeSpeed.Balanced;
    /// <summary>Encode in 10-bit even from 8-bit sources (smaller and less banding with HEVC and AV1).</summary>
    public bool TenBit { get; init; } = true;
    /// <summary>Write Matroska whatever the source container (else MP4 stays MP4; other containers become MKV).</summary>
    public bool ForceMkv { get; init; }
    /// <summary>Keep the result only if it is at least this much smaller; otherwise the file is marked "not worth it".</summary>
    public int MinSavingsPercent { get; init; } = 10;
    /// <summary>
    /// Keep the original file and write the re-encoded copy alongside it (with the target codec appended to its name),
    /// leaving the library entry pointing at the original. Custom runs only.
    /// </summary>
    public bool KeepOriginal { get; init; }
}

public sealed record TranscodeRule
{
    public const int MaxNameLength = 100;
    /// <summary>The rule name a run with its own options (<see cref="Krakarr.Core.Domain.TranscodeTrigger.Custom"/>) is shown under.</summary>
    public const string CustomName = "Custom";

    public string Name { get; init; } = "Rule";
    public bool Enabled { get; init; } = true;
    public TranscodeConditions Conditions { get; init; } = new();
    public TranscodeAction Action { get; init; } = new();

    /// <summary>What's wrong with the rule, or null.</summary>
    public string? Validate() => Validate(allowKeepOriginal: false);

    internal string? Validate(bool allowKeepOriginal)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaxNameLength) return $"Rule names must be 1 to {MaxNameLength} characters";
        return (ActionProblem(allowKeepOriginal) ?? ConditionProblem()) is { } problem ? $"{Name}: {problem}" : null;
    }

    private string? ActionProblem(bool allowKeepOriginal)
    {
        var a = Action;
        if (!allowKeepOriginal && a.KeepOriginal) return "keeping both files is only available for custom re-encodes";
        if (a.Quality is < 0 or > 51) return "quality must be between 0 and 51";
        if (a.BitrateKbps is < 100 or > 200_000) return "the bitrate must be between 100 and 200000 kbit/s";
        if (a.MinSavingsPercent is < 0 or > 95) return "the minimum saving must be between 0 and 95 %";
        if (a.Encoder is not { Length: > 0 } encoder) return null;
        if (EncoderCatalog.Find(encoder) is not { } known) return $"unknown encoder {encoder}";
        return known.Codec != a.Codec ? $"{encoder} doesn't encode {CodecNames.Display(a.Codec)}" : null;
    }

    private string? ConditionProblem()
    {
        var c = Conditions;
        if (c.MinAgeDays is < 0 or > 3650) return "the minimum age must be between 0 and 3650 days";
        if (c.BitDepth is not (null or 8 or 10 or 12)) return "bit depth must be 8, 10 or 12";
        if (c.DynamicRanges.Any(r => !RangeClass.All.Contains(r))) return "unknown dynamic range";
        return c.MinResolution is { } min && c.MaxResolution is { } max && min > max ? "the minimum resolution is above the maximum" : null;
    }
}

/// <summary>
/// Encoding options given for one run by hand (<see cref="Krakarr.Core.Domain.TranscodeTrigger.Custom"/>): stored on the
/// job as JSON and used, as a rule without conditions, instead of the saved rules.
/// </summary>
public static class CustomTranscode
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The rule a custom run encodes with: no conditions, so every file with a known codec qualifies.</summary>
    public static TranscodeRule Rule(TranscodeAction action) => new()
    {
        Name = TranscodeRule.CustomName,
        Conditions = new() { DynamicRanges = [.. RangeClass.All] },
        Action = action,
    };

    /// <summary>What's wrong with the options, or null.</summary>
    public static string? Validate(TranscodeAction action) =>
        Rule(action).Validate(allowKeepOriginal: true) is { } problem ? problem[(TranscodeRule.CustomName.Length + 2)..] : null;

    public static string Serialize(TranscodeAction action) => JsonSerializer.Serialize(action, Json);

    /// <summary>True when <paramref name="job"/> is a custom run configured to keep both files.</summary>
    public static bool KeepsOriginal(Krakarr.Core.Domain.TranscodeJob job) =>
        job.Trigger == Krakarr.Core.Domain.TranscodeTrigger.Custom && Parse(job.Options)?.KeepOriginal == true;

    /// <summary>The options stored on a job, or null when they are missing or can't be read.</summary>
    public static TranscodeAction? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<TranscodeAction>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The ordered rules: the first enabled rule a file matches decides what happens to it.</summary>
public sealed record TranscodeRuleSet : ISettingsSection
{
    public static string SectionKey => "transcoding-rules";
    public const int MaxRules = 50;

    public List<TranscodeRule> Rules { get; init; } = [];

    public string? Validate()
    {
        if (Rules.Count > MaxRules) return $"At most {MaxRules} rules";
        if (Rules.GroupBy(r => r.Name.Trim(), StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) return "Rule names must be unique";
        return Rules.Select(r => r.Validate()).FirstOrDefault(e => e is not null);
    }

    /// <summary>Built-in starting points.</summary>
    public static IReadOnlyList<TranscodeRule> Presets { get; } =
    [
        new()
        {
            Name = "H.264 → HEVC (balanced)",
            Conditions = new() { Codecs = ["AVC", "MPEG-2", "MPEG-4", "VC-1"], MinBitrateMbps = 3, MinAgeDays = 14 },
            Action = new() { Codec = TargetCodec.Hevc, Quality = 24, Speed = EncodeSpeed.Balanced, TenBit = true, MinSavingsPercent = 15 },
        },
        new()
        {
            Name = "H.264 → AV1 (max savings)",
            Conditions = new() { Codecs = ["AVC", "MPEG-2", "MPEG-4", "VC-1"], MinBitrateMbps = 2, MinAgeDays = 14 },
            Action = new() { Codec = TargetCodec.Av1, Quality = 26, Speed = EncodeSpeed.Slow, TenBit = true, MinSavingsPercent = 20 },
        },
    ];
}

public static class CodecNames
{
    /// <summary>The media info name of a target ("HEVC", "AV1"), as stored on files.</summary>
    public static string MediaInfo(TargetCodec codec) => codec switch
    {
        TargetCodec.Av1 => "AV1",
        _ => "HEVC",
    };

    public static string Display(TargetCodec codec) => codec switch
    {
        TargetCodec.Av1 => "AV1",
        _ => "HEVC",
    };

    /// <summary>ffprobe's codec_name of a target.</summary>
    public static string Ffprobe(TargetCodec codec) => codec switch
    {
        TargetCodec.Av1 => "av1",
        _ => "hevc",
    };
}
