using Krakarr.Core.Domain;

namespace Krakarr.Media.CustomFormats;

/// <summary>What releases of a title are judged by besides its quality profile.</summary>
/// <param name="Languages">Wanted audio languages, most preferred first; null or empty = any.</param>
/// <param name="Formats">The library's custom formats (null = none).</param>
/// <param name="Blocklist">The title's blocklisted releases (null = none).</param>
/// <param name="Revisions">What PROPER and REPACK releases count for (null = preferred, but no reason to replace a file).</param>
public sealed record ReleaseCriteria(IReadOnlyList<string>? Languages = null, CustomFormatSet? Formats = null, ReleaseBlocklist? Blocklist = null,
    RevisionRules? Revisions = null)
{
    /// <summary>Any language, no custom formats and nothing blocklisted.</summary>
    public static ReleaseCriteria None { get; } = new();
}
