using Krakarr.Core.Domain;
using Krakarr.Media.Parsing;

namespace Krakarr.Media.CustomFormats;

/// <summary>Common release parsing, language/format matching, and profile checks shared by movies and episodes.</summary>
public readonly record struct ReleaseEvaluation(
    ParsedRelease Parsed,
    IReadOnlyList<string> Languages,
    int? LanguageRank,
    IReadOnlyList<MatchedFormat> CustomFormats,
    int CustomFormatScore)
{
    public static ReleaseEvaluation ParseAndScore(
        ReleaseInfo release,
        QualityProfile profile,
        IReadOnlyList<string>? wantedLanguages,
        CustomFormatSet? formats,
        ReleaseBlocklist? blocklist,
        List<string> rejections)
    {
        var parsed = ReleaseParser.Parse(release.Title);
        if (blocklist?.IsBlocked(release) == true)
        {
            rejections.Add("Release is blocklisted");
        }

        var releaseLanguages = ReleaseLanguages.Resolve(parsed, release);
        var languageRank = ReleaseLanguages.PreferenceRank(releaseLanguages, wantedLanguages);
        var matched = formats is { Count: > 0 }
            ? formats.Match(new CustomFormatInput
            {
                Parsed = parsed,
                Languages = releaseLanguages,
                IndexerName = release.IndexerName,
                Size = release.Size,
            })
            : [];
        var score = profile.FormatScore(matched.Select(m => m.Id));

        return new ReleaseEvaluation(parsed, releaseLanguages, languageRank, matched, score);
    }

    public void CheckProfileAndLanguage(
        ReleaseInfo release,
        QualityProfile profile,
        IReadOnlyList<string>? wantedLanguages,
        List<string> rejections)
    {
        if (LanguageRank is null)
        {
            rejections.Add(ReleaseLanguages.Rejection(Languages, wantedLanguages!));
        }

        ProfileChecks.CheckQuality(profile, Parsed.Quality, rejections);
        ProfileChecks.CheckSeedersAndScore(profile, release, CustomFormatScore, rejections);
    }

    /// <summary>True when <paramref name="parsedTitle"/> normalizes to <paramref name="title"/>, <paramref name="secondaryTitle"/>, or any alternate title.</summary>
    public static bool TitleMatchesAny(
        string? parsedTitle,
        string title,
        string? secondaryTitle,
        IEnumerable<string> alternateTitles,
        Func<string, string>? normalize = null)
    {
        var norm = normalize ?? ReleaseParser.NormalizeTitle;
        var normalized = ReleaseParser.NormalizeTitle(parsedTitle);
        return normalized.Length > 0
            && (normalized == norm(title)
                || (!string.IsNullOrEmpty(secondaryTitle) && normalized == norm(secondaryTitle))
                || alternateTitles.Any(t => normalized == norm(t)));
    }
}
