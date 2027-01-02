using Krakarr.Core.Domain;

namespace Krakarr.Media.Parsing;

public sealed record ParsedRelease
{
    public required string ReleaseTitle { get; init; }
    /// <summary>Parsed media title (movie or series), human readable.</summary>
    public string? Title { get; init; }
    public int? Year { get; init; }
    public Quality Quality { get; init; } = Qualities.Unknown;
    public bool IsProper { get; init; }
    public bool IsRepack { get; init; }
    /// <summary>1 for a first release, 2 for a PROPER or REPACK, 3 for a REPACK2 or REAL PROPER, and so on.</summary>
    public int Revision { get; init; } = 1;
    public string? ReleaseGroup { get; init; }
    public int? SeasonNumber { get; init; }
    public IReadOnlyList<int> EpisodeNumbers { get; init; } = [];
    /// <summary>
    /// Absolute episode numbers of an anime-style name without a season ("Show - 1071", "Show - 01-12"). Only set when
    /// the name has no season/episode numbers; series of anime libraries map them with <c>Episode.AbsoluteNumber</c>.
    /// </summary>
    public IReadOnlyList<int> AbsoluteEpisodeNumbers { get; init; } = [];
    /// <summary>
    /// Air date of a daily show's name without a season ("Show.2024.03.15", "Show 15-03-2024"). Only set when the name has no
    /// season/episode numbers; series with daily numbering map it with <c>Episode.AirDate</c>.
    /// </summary>
    public DateOnly? AirDate { get; init; }
    /// <summary>Audio languages tagged in the name (<see cref="MediaLanguages"/> codes), in order of appearance.</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];
    /// <summary>Tagged MULTi / DUAL: several audio tracks, usually including the original (English) one.</summary>
    public bool IsMultiLanguage { get; init; }
    /// <summary>Dynamic range formats tagged in the name (<see cref="ReleaseTags.Hdr"/> values).</summary>
    public IReadOnlyList<string> Hdr { get; init; } = [];
    /// <summary>Normalized video codec (<see cref="ReleaseTags.Codecs"/> values), or null.</summary>
    public string? VideoCodec { get; init; }
    /// <summary>Audio formats tagged in the name (<see cref="ReleaseTags.Audio"/> values), best first.</summary>
    public IReadOnlyList<string> Audio { get; init; } = [];
    /// <summary>Audio channel layout ("7.1", "5.1", "2.0"), or null.</summary>
    public string? AudioChannels { get; init; }
    /// <summary>Editions tagged in the name (<see cref="ReleaseTags.Editions"/> values), in order of appearance.</summary>
    public IReadOnlyList<string> Editions { get; init; } = [];
    /// <summary>Streaming service the release was taken from (<see cref="ReleaseTags.StreamingServices"/> codes), or null.</summary>
    public string? StreamingService { get; init; }
    public bool Is3D { get; init; }
    public bool HasHardcodedSubs { get; init; }
    public bool IsUpscaled { get; init; }
    public bool IsSeasonPack => SeasonNumber is not null && EpisodeNumbers.Count == 0;
    public bool IsEpisode => EpisodeNumbers.Count > 0;
    public bool IsAbsolute => SeasonNumber is null && AbsoluteEpisodeNumbers.Count > 0;
    public bool IsDaily => SeasonNumber is null && AirDate is not null;
    /// <summary>Dolby Vision with no HDR10/HDR10+ fallback layer: plays with wrong colours on non-DV displays.</summary>
    public bool IsDolbyVisionOnly => Hdr.Contains(ReleaseTags.DolbyVision) && !Hdr.Contains(ReleaseTags.Hdr10) && !Hdr.Contains(ReleaseTags.Hdr10Plus);
}
