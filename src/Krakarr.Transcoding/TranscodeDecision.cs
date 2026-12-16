using System.Globalization;
using Krakarr.Media.Files;

namespace Krakarr.Transcoding;

/// <summary>What the rules look at for one library file.</summary>
/// <param name="FullPath">Absolute path of the video.</param>
/// <param name="ItemFolder">The movie or series folder, to tell which root folder it is under.</param>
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

/// <summary>The rule a file matched, or why none did.</summary>
public sealed record RuleMatch(TranscodeRule? Rule, string? Reason)
{
    public bool Matched => Rule is not null;
}

/// <summary>Which rule applies to a file. Pure: the caller loads the facts.</summary>
public static class TranscodeDecisionEngine
{
    /// <summary>
    /// The first enabled rule whose conditions all hold. <paramref name="manual"/> (queued by hand) ignores the minimum
    /// age and the "not worth it" mark, but never the title's own "never re-encode".
    /// </summary>
    public static RuleMatch Match(TranscodeCandidate file, IReadOnlyList<TranscodeRule> rules, DateTimeOffset now, bool manual = false)
    {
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

        return new(null, first ?? "No enabled rule");
    }

    /// <summary>Why <paramref name="rule"/> doesn't apply, or null when it does.</summary>
    public static string? Fails(TranscodeRule rule, TranscodeCandidate file, MediaInfoSummary info, DateTimeOffset now, bool manual = false)
    {
        var c = rule.Conditions;
        var codec = info.VideoCodec!;
        // Never "re-encode" into the codec the file already has.
        if (string.Equals(codec, CodecNames.MediaInfo(rule.Action.Codec), StringComparison.OrdinalIgnoreCase))
            return $"already {codec}";
        if (c.Codecs.Count > 0 && !c.Codecs.Contains(codec, StringComparer.OrdinalIgnoreCase)) return $"{codec} isn't one of {string.Join(", ", c.Codecs)}";
        if (c.ExcludeCodecs.Contains(codec, StringComparer.OrdinalIgnoreCase)) return $"{codec} is excluded";

        var resolution = info.Resolution;
        if (c.MinResolution is { } min && (resolution == 0 || resolution < min)) return $"below {min}p";
        if (c.MaxResolution is { } max && (resolution == 0 || resolution > max)) return $"above {max}p";

        if (c.MinBitrateMbps is { } minRate && file.BitrateMbps is { } rate && rate < minRate)
            return string.Create(CultureInfo.InvariantCulture, $"already {rate:0.#} Mbit/s");
        if (c.MinSizeMb is { } minSize && file.Size < minSize * 1024 * 1024) return $"smaller than {minSize} MB";

        if (!c.DynamicRanges.Contains(file.Range, StringComparer.OrdinalIgnoreCase)) return $"{file.Range} files are excluded";
        if (c.BitDepth is { } depth && (info.BitDepth ?? 8) != depth) return $"not {depth}-bit";

        if (c.LibraryIds.Count > 0 && !c.LibraryIds.Contains(file.LibraryId)) return "in another library";
        if (c.QualityProfileIds.Count > 0 && !c.QualityProfileIds.Contains(file.QualityProfileId)) return "another quality profile";
        if (c.RootFolders.Count > 0 && !c.RootFolders.Any(r => MediaFolder.IsInside(r, file.ItemFolder))) return "under another root folder";

        if (!manual && c.MinAgeDays > 0 && now - file.DateAdded < TimeSpan.FromDays(c.MinAgeDays))
            return $"in the library for less than {c.MinAgeDays} days";
        return null;
    }
}
