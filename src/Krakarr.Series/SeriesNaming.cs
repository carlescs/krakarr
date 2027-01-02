using System.Globalization;
using System.Text.RegularExpressions;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Media.Files;
using Krakarr.Media.Parsing;

namespace Krakarr.Series;

public static partial class SeriesNaming
{
    /// <summary>Series title without a trailing disambiguation year, e.g. "Doctor Who (2005)" → "Doctor Who".</summary>
    public static string BaseTitle(string title) => TrailingYear().Replace(title, string.Empty).Trim();

    public static string NormalizedTitle(string title) => ReleaseParser.NormalizeTitle(BaseTitle(title));

    public static string EpisodeCode(int season, IEnumerable<int> episodes) =>
        $"S{season:00}" + string.Concat(episodes.Order().Select(e => $"E{e:00}"));

    public static string BuildSeriesFolder(Core.Domain.Series series, string template) =>
        FileNameBuilder.Build(template, SeriesTokens(series));

    public static string BuildSeasonFolder(int season, string template) =>
        season == 0 ? "Specials" : FileNameBuilder.Build(template, new Dictionary<string, string?> { ["Season"] = Two(season) });

    /// <summary>
    /// File name in the format the series uses: <see cref="MediaManagementSettings.ContinuousEpisodeFileFormat"/> with continuous
    /// numbering, <see cref="MediaManagementSettings.DailyEpisodeFileFormat"/> with daily numbering, else (also for episodes without
    /// an absolute number or air date, and specials of continuous series) <see cref="MediaManagementSettings.EpisodeFileFormat"/>.
    /// </summary>
    public static string BuildEpisodeFileName(Core.Domain.Series series, IReadOnlyList<Episode> episodes, Quality quality, string? releaseGroup, MediaManagementSettings media, string extension,
        MediaInfoSummary? mediaInfo = null) =>
        BuildEpisodeFileName(series, episodes, quality, releaseGroup, FileFormat(series, episodes, media), extension, mediaInfo);

    private static string FileFormat(Core.Domain.Series series, IReadOnlyList<Episode> episodes, MediaManagementSettings media)
    {
        if (series.ContinuousNumbering && AbsoluteNumbers(episodes) is not null) return media.ContinuousEpisodeFileFormat;
        return series.UsesDailyNumbering && AirDate(episodes) is not null ? media.DailyEpisodeFileFormat : media.EpisodeFileFormat;
    }

    /// <summary>"2024-03-15"; null when the episodes have no air date or not the same one.</summary>
    private static string? AirDate(IEnumerable<Episode> episodes) =>
        episodes.Select(e => e.AirDate).Distinct().ToList() is [{ } date] ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    /// <summary>Why a format can't name a daily show's files, or null: scans must be able to read the date or the numbers back.</summary>
    public static string? DailyFormatProblem(string? format)
    {
        var date = new DateOnly(2024, 3, 15);
        var series = new Core.Domain.Series { Title = "Show", Year = 2020, Path = string.Empty };
        var episode = new Episode { SeasonNumber = 2, EpisodeNumber = 3, AirDate = date, Title = "Title" };
        var parsed = ReleaseParser.Parse(BuildEpisodeFileName(series, [episode], Qualities.WebDl1080, "GRP", format ?? string.Empty, ".mkv"));
        return parsed.AirDate == date || parsed is { SeasonNumber: 2, EpisodeNumbers: [3] }
            ? null
            : "The daily episode file format must contain {Air Date} or S{Season}E{Episode}, set apart from other text, so Krakarr can recognize the files";
    }

    /// <summary>Why a format can't name files by continuous number, or null: scans must be able to read the number back.</summary>
    public static string? ContinuousFormatProblem(string? format)
    {
        var series = new Core.Domain.Series { Title = "Show", Year = 2020, Path = string.Empty };
        var episode = new Episode { SeasonNumber = 2, EpisodeNumber = 3, AbsoluteNumber = 14, Title = "Title" };
        var name = BuildEpisodeFileName(series, [episode], Qualities.WebDl1080, "GRP", format ?? string.Empty, ".mkv");
        return ReleaseParser.AbsoluteEpisodesOfNamedFile(name) is [14]
            ? null
            : "The continuous episode file format must contain \" - {Absolute Episode}\" after the title, followed by a space or the end, so Krakarr can recognize the files";
    }

    /// <summary>"014", or "014-015" for consecutive episodes; null when they have no numbers, gaps between them, or are specials.</summary>
    private static string? AbsoluteNumbers(IEnumerable<Episode> episodes)
    {
        var numbers = episodes.Select(e => e.SeasonNumber > 0 ? e.AbsoluteNumber : null).Order().ToList();
        if (numbers.Count == 0 || numbers[0] is not { } first || numbers[^1] is not { } last) return null;
        if (!numbers.SequenceEqual(Enumerable.Range(first, numbers.Count).Select(n => (int?)n))) return null;
        var text = first.ToString("000", CultureInfo.InvariantCulture);
        return last == first ? text : $"{text}-{last.ToString("000", CultureInfo.InvariantCulture)}";
    }

    public static string BuildEpisodeFileName(Core.Domain.Series series, IReadOnlyList<Episode> episodes, Quality quality, string? releaseGroup, string template, string extension,
        MediaInfoSummary? mediaInfo = null)
    {
        var ordered = episodes.OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).ToList();
        var tokens = SeriesTokens(series);
        tokens["Season"] = Two(ordered[0].SeasonNumber);
        tokens["Episode"] = string.Join("-E", ordered.Select(e => Two(e.EpisodeNumber)));
        tokens["Absolute Episode"] = AbsoluteNumbers(ordered);
        tokens["Air Date"] = AirDate(ordered);
        tokens["Episode Title"] = string.Join(" + ", ordered.Select(e => e.Title).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct());
        tokens["Quality"] = quality.Name;
        tokens["Release Group"] = releaseGroup;
        MediaInfoChecks.AddTokens(tokens, mediaInfo);
        return FileNameBuilder.Build(template, tokens) + extension.ToLowerInvariant();
    }

    private static Dictionary<string, string?> SeriesTokens(Core.Domain.Series s) => new()
    {
        ["Series Title"] = s.Title,
        ["Series CleanTitle"] = new string(s.Title.Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()),
        ["Series Year"] = s.Year > 0 && !TrailingYear().IsMatch(s.Title) ? s.Year.ToString(CultureInfo.InvariantCulture) : null,
        ["TmdbId"] = s.TmdbId?.ToString(CultureInfo.InvariantCulture),
        ["TvdbId"] = s.TvdbId?.ToString(CultureInfo.InvariantCulture),
        ["ImdbId"] = s.ImdbId,
    };

    private static string Two(int n) => n.ToString("00", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\s*\((?:19|20)\d{2}\)\s*$")]
    private static partial Regex TrailingYear();
}
