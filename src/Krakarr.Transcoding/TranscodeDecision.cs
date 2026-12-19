using System.Globalization;
using Krakarr.Media.Files;

namespace Krakarr.Transcoding;

/// <summary>What the rules look at for one library file.</summary>
/// <param name="FullPath">Absolute path of the video.</param>
/// <param name="ItemFolder">The movie or series folder, to tell which root folder it is under.</param>
/// <param name="DateAdded">Since when the file counts as in the library, for the minimum age (see <see cref="TranscodeLibrary.WithFileAge"/>).</param>
/// <param name="Excluded">The title is set to never be re-encoded.</param>
/// <param name="SkippedAtSize">The size the file had when a re-encode was skipped ("not worth it"), if any.</param>
/// <param name="Active">A job for the file is waiting or running.</param>
public sealed record TranscodeCandidate(
    string FullPath,
    string ItemFolder,
    long Size,
    MediaInfoSummary? Info,
    int LibraryId,
    int QualityProfileId,
    DateTimeOffset DateAdded,
    bool Excluded = false,
    long? SkippedAtSize = null,
    bool Active = false)
{
    /// <summary>Overall bitrate (Mbit/s) from size and duration; null when the duration is unknown.</summary>
    public double? BitrateMbps => Info?.DurationSeconds is { } d && d > 0 ? Size * 8.0 / d / 1_000_000 : null;

    /// <summary>The <see cref="RangeClass"/> of the video.</summary>
    public string Range => Info?.DynamicRange switch
    {
        null => RangeClass.Sdr,
        DynamicRange.Hdr10 => RangeClass.Hdr10,
        DynamicRange.Hdr10Plus => RangeClass.Hdr10Plus,
        DynamicRange.Hlg => RangeClass.Hlg,
        DynamicRange.DolbyVision or DynamicRange.DolbyVisionHdr10 or DynamicRange.DolbyVisionHdr10Plus => RangeClass.DolbyVision,
        _ => RangeClass.Sdr,
    };

    public bool IsHdr => Range != RangeClass.Sdr;
}

/// <summary>
/// The rule a file matched, or why none did. <paramref name="Fallback"/>: when no rule matched only because of the rules'
/// conditions, the rule forcing the file would use (null when forcing would not help either).
/// </summary>
public sealed record RuleMatch(TranscodeRule? Rule, string? Reason, TranscodeRule? Fallback = null)
{
    public bool Matched => Rule is not null;
}

/// <summary>Which rule applies to a file. Pure: the caller loads the facts.</summary>
public static class TranscodeDecisionEngine
{
    /// <summary>
    /// The first enabled rule whose conditions all hold. <paramref name="manual"/> (queued by hand) ignores the minimum
    /// age and the "not worth it" mark, but never the title's own "never re-encode". <paramref name="force"/> (also by
    /// hand) falls back, when no rule matches, to the first enabled rule that encodes to another codec than the file's,
    /// whatever its other conditions.
    /// </summary>
    public static RuleMatch Match(
        TranscodeCandidate file, IReadOnlyList<TranscodeRule> rules, DateTimeOffset now, bool manual = false, bool force = false)
    {
        manual |= force;
        if (file.Excluded) return new(null, "This title is set to never be re-encoded");
        if (file.Active) return new(null, "Already queued");
        if (!manual && file.SkippedAtSize == file.Size) return new(null, "Already tried: re-encoding didn't save enough space");
        if (file.Info is not { VideoCodec: not null } info) return new(null, "The video's codec is unknown (media info not read)");

        string? first = null;
        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            var reason = Fails(rule, file, info, now, manual);
            if (reason is null) return new(rule, null);
            first ??= $"{rule.Name}: {reason}";
        }

        var forced = Forced(rules, info.VideoCodec);
        return force ? forced : new(null, first ?? "No enabled rule", forced.Rule);
    }

    /// <summary>
    /// A run with its own options (<see cref="CustomTranscode"/>): <paramref name="custom"/> applies to any file whose codec
    /// is known, even one already in the target codec (re-encoding it at another quality), but never past the title's own
    /// "never re-encode" or a job already waiting for the file.
    /// </summary>
    public static RuleMatch MatchCustom(TranscodeCandidate file, TranscodeRule custom)
    {
        if (file.Excluded) return new(null, "This title is set to never be re-encoded");
        if (file.Active) return new(null, "Already queued");
        return file.Info is { VideoCodec: not null } ? new(custom, null) : new(null, "The video's codec is unknown (media info not read)");
    }

    /// <summary>The first enabled rule that encodes to another codec than <paramref name="codec"/>, whatever its conditions.</summary>
    private static RuleMatch Forced(IReadOnlyList<TranscodeRule> rules, string codec)
    {
        if (rules.FirstOrDefault(r => r.Enabled && !IsTarget(r, codec)) is { } rule) return new(rule, null);
        if (!rules.Any(r => r.Enabled)) return new(null, "No enabled rule");
        return new(null, $"Every enabled rule encodes to {codec}, the codec the file already has");
    }

    /// <summary>Why <paramref name="rule"/> doesn't apply, or null when it does.</summary>
    public static string? Fails(TranscodeRule rule, TranscodeCandidate file, MediaInfoSummary info, DateTimeOffset now, bool manual = false) =>
        CodecFails(rule, info.VideoCodec!)
        ?? PictureFails(rule.Conditions, file, info)
        ?? PlacementFails(rule.Conditions, file)
        ?? AgeFails(rule.Conditions, file, now, manual);

    private static string? CodecFails(TranscodeRule rule, string codec)
    {
        var c = rule.Conditions;
        // Never "re-encode" into the codec the file already has.
        if (IsTarget(rule, codec)) return $"already {codec}";
        if (c.Codecs.Count > 0 && !c.Codecs.Contains(codec, StringComparer.OrdinalIgnoreCase)) return $"{codec} isn't one of {string.Join(", ", c.Codecs)}";
        return c.ExcludeCodecs.Contains(codec, StringComparer.OrdinalIgnoreCase) ? $"{codec} is excluded" : null;
    }

    /// <summary>Whether <paramref name="codec"/> (media info's name) is what <paramref name="rule"/> encodes to.</summary>
    private static bool IsTarget(TranscodeRule rule, string codec) =>
        string.Equals(codec, CodecNames.MediaInfo(rule.Action.Codec), StringComparison.OrdinalIgnoreCase);

    /// <summary>Resolution, bitrate, size, dynamic range and bit depth.</summary>
    private static string? PictureFails(TranscodeConditions c, TranscodeCandidate file, MediaInfoSummary info)
    {
        var resolution = info.Resolution;
        if (c.MinResolution is { } min && (resolution == 0 || resolution < min)) return $"below {min}p";
        if (c.MaxResolution is { } max && (resolution == 0 || resolution > max)) return $"above {max}p";

        if (c.MinBitrateMbps is { } minRate && file.BitrateMbps is { } rate && rate < minRate)
            return string.Create(CultureInfo.InvariantCulture, $"already {rate:0.#} Mbit/s");
        if (c.MinSizeMb is { } minSize && file.Size < minSize * 1024 * 1024) return $"smaller than {minSize} MB";

        if (!c.DynamicRanges.Contains(file.Range, StringComparer.OrdinalIgnoreCase)) return $"{file.Range} files are excluded";
        return c.BitDepth is { } depth && (info.BitDepth ?? 8) != depth ? $"not {depth}-bit" : null;
    }

    /// <summary>Library, quality profile and root folder.</summary>
    private static string? PlacementFails(TranscodeConditions c, TranscodeCandidate file)
    {
        if (c.LibraryIds.Count > 0 && !c.LibraryIds.Contains(file.LibraryId)) return "in another library";
        if (c.QualityProfileIds.Count > 0 && !c.QualityProfileIds.Contains(file.QualityProfileId)) return "another quality profile";
        return c.RootFolders.Count > 0 && !c.RootFolders.Any(r => MediaFolder.IsInside(r, file.ItemFolder)) ? "under another root folder" : null;
    }

    private static string? AgeFails(TranscodeConditions c, TranscodeCandidate file, DateTimeOffset now, bool manual) =>
        !manual && c.MinAgeDays > 0 && now - file.DateAdded < TimeSpan.FromDays(c.MinAgeDays)
            ? $"in the library for less than {c.MinAgeDays} days"
            : null;
}
