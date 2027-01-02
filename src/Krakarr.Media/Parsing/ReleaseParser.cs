using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Krakarr.Core.Domain;

namespace Krakarr.Media.Parsing;

/// <summary>Parses scene/p2p release names into title, year, quality, group and episode info.</summary>
public static partial class ReleaseParser
{
    private static readonly string[] VideoExtensions = [".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts", ".m2ts", ".webm", ".mpg", ".mpeg", ".vob"];

    public static ParsedRelease Parse(string releaseTitle)
    {
        var stripped = StripExtension(releaseTitle.Trim());
        var title = LeadingTag().Replace(stripped, string.Empty);
        var normalized = Separators().Replace(title, " ").Trim();

        var (season, episodes) = ParseEpisodes(normalized);
        var aired = season is null ? ParseAirDate(normalized) : null;
        var absolute = season is null && aired is null ? ParseAbsoluteEpisodes(normalized) : null;
        var (mediaTitle, year) = (aired?.Index ?? absolute?.Index, season) switch
        {
            ({ } index, _) => ParseTitleBefore(normalized[..index]),
            (_, not null) => ParseSeriesTitle(normalized),
            _ => ParseMovieTitle(normalized),
        };

        // Language tags come after the title, so titles like "French Kiss" or "The Italian Job" are not mistaken for one.
        var titleEnd = mediaTitle is null ? -1 : normalized.IndexOf(mediaTitle, StringComparison.OrdinalIgnoreCase);
        var tail = titleEnd >= 0 ? normalized[(titleEnd + mediaTitle!.Length)..] : normalized;
        // The group name ("-DV", "-HC") is not a tag.
        var group = ParseReleaseGroup(title);
        // Fansub groups tag the front of anime names: "[SubsPlease] Show - 05 (1080p)".
        if (group is null && absolute is not null && FansubGroup().Match(stripped) is { Success: true } fansub) group = fansub.Groups["group"].Value.Trim();
        var tags = ReleaseTags.Detect(group is null ? tail : ReleaseGroupRegex().Replace(tail, string.Empty));
        var videoCodec = ParseVideoCodec(tail);

        return new ParsedRelease
        {
            ReleaseTitle = releaseTitle,
            Title = mediaTitle,
            Year = year,
            Quality = ParseQuality(normalized),
            IsProper = ProperRegex().IsMatch(tail),
            IsRepack = RepackRegex().IsMatch(tail),
            Revision = ParseRevision(tail),
            ReleaseGroup = group,
            SeasonNumber = season,
            EpisodeNumbers = episodes,
            AbsoluteEpisodeNumbers = absolute?.Numbers ?? [],
            AirDate = aired?.Date,
            Languages = ParseLanguages(tail),
            IsMultiLanguage = MultiLanguageRegex().IsMatch(tail),
            Hdr = tags.Hdr,
            VideoCodec = videoCodec,
            Audio = tags.Audio,
            AudioChannels = tags.Channels,
            Editions = tags.Editions,
            StreamingService = tags.StreamingService,
            Is3D = tags.Is3D,
            HasHardcodedSubs = tags.HardcodedSubs,
            IsUpscaled = tags.Upscaled,
        };
    }

    /// <summary>The highest revision a (separator-normalized) release name is tagged with, see <see cref="ParsedRelease.Revision"/>.</summary>
    private static int ParseRevision(string text)
    {
        var revision = 1;
        foreach (Match m in RevisionRegex().Matches(text))
        {
            var number = m.Groups["number"] is { Success: true } n ? n.Value[0] - '0' : 1;
            revision = Math.Max(revision, 1 + number + (m.Groups["real"].Success ? 1 : 0));
        }

        return revision;
    }

    /// <summary>Audio languages tagged in a (separator-normalized) release name, in order of appearance.</summary>
    public static IReadOnlyList<string> ParseLanguages(string text)
    {
        List<string>? found = null;
        foreach (Match m in LanguageRegex.Matches(text))
        {
            if (LanguageTokens.TryGetValue(m.Value, out var code) && !(found ??= []).Contains(code)) found.Add(code);
        }

        return found ?? (IReadOnlyList<string>)[];
    }

    public static bool IsVideoFile(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static Quality ParseQuality(string name)
    {
        var text = Separators().Replace(StripExtension(name), " ");
        var resolution = ResolutionIn(text);
        var source = ParseSource(text);
        return Qualities.Find(source, resolution);
    }

    /// <summary>Resolution written in the name (2160, 1080, 720, 576, 480), or 0 when it names none.</summary>
    public static int ParseResolution(string name) => ResolutionIn(Separators().Replace(StripExtension(name), " "));

    /// <summary>Normalized video codec ("x264", "x265", "xvid", "av1") or null.</summary>
    public static string? ParseVideoCodec(string name)
    {
        var text = Separators().Replace(name, " ");
        if (CodecX265().IsMatch(text)) return "x265";
        if (CodecX264().IsMatch(text)) return "x264";
        if (CodecXvid().IsMatch(text)) return "xvid";
        if (CodecAv1().IsMatch(text)) return "av1";
        return null;
    }

    /// <summary>Lower-case, accent-free, alphanumeric-only form used to compare titles.</summary>
    public static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var decomposed = title.Replace("&", " and ").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        var result = sb.ToString();
        return result.StartsWith("the", StringComparison.Ordinal) && result.Length > 6 ? result[3..] : result;
    }

    private static string StripExtension(string title)
    {
        var ext = Path.GetExtension(title);
        return VideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) || ext.Equals(".torrent", StringComparison.OrdinalIgnoreCase)
            ? title[..^ext.Length]
            : title;
    }

    private static (string? Title, int? Year) ParseMovieTitle(string text)
    {
        // Prefer the last plausible year so titles like "2001 A Space Odyssey 1968" work.
        var matches = YearRegex().Matches(text);
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            if (m.Index == 0)
            {
                continue;
            }

            var candidate = CleanTitle(text[..m.Index]);
            if (candidate.Length > 0)
            {
                return (candidate, int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture));
            }
        }

        // No year: title is everything up to the first quality/technical token.
        var tokenMatch = TechnicalTokenRegex().Match(text);
        var titlePart = tokenMatch.Success && tokenMatch.Index > 0 ? text[..tokenMatch.Index] : text;
        var cleaned = CleanTitle(titlePart);
        return (cleaned.Length > 0 ? cleaned : null, null);
    }

    private static (string? Title, int? Year) ParseSeriesTitle(string text)
    {
        var m = EpisodeRegex().Match(text);
        if (!m.Success)
        {
            m = SeasonPackRegex().Match(text);
        }

        var before = m.Success ? text[..m.Index] : text;
        // "Show - 2024-03-15 - S29E20": the date is the episode's, not the year of the series.
        if (ParseAirDate(before) is { Index: > 0 } aired) before = before[..aired.Index];
        return ParseTitleBefore(before);
    }

    private static (int? Season, List<int> Episodes) ParseEpisodes(string text)
    {
        var m = EpisodeRegex().Match(text);
        if (m.Success)
        {
            var season = int.Parse(m.Groups["season"].Value, CultureInfo.InvariantCulture);
            var episodes = m.Groups["episode"].Captures.Select(c => int.Parse(c.Value, CultureInfo.InvariantCulture)).ToList();
            if (m.Groups["rangeEnd"].Success && episodes.Count == 1)
            {
                var end = int.Parse(m.Groups["rangeEnd"].Value, CultureInfo.InvariantCulture);
                for (var e = episodes[0] + 1; e <= end && e - episodes[0] < 100; e++)
                {
                    episodes.Add(e);
                }
            }

            return (season, episodes);
        }

        var sp = SeasonPackRegex().Match(text);
        return sp.Success ? (int.Parse(sp.Groups["season"].Value, CultureInfo.InvariantCulture), []) : (null, []);
    }

    /// <summary>
    /// Absolute episode numbers after a " - " ("Show - 05", "Show - 1071v2", "Show - 01-12"), followed by the end of the
    /// name, a bracket or a space. Years ("Show - 2019") are not episode numbers, and names with a year after the number
    /// are left to the movie parser. Index is where the dash starts.
    /// </summary>
    private static (int Index, List<int> Numbers)? ParseAbsoluteEpisodes(string text)
    {
        var m = AbsoluteEpisodeRegex().Match(text);
        if (!m.Success || m.Index == 0) return null;
        var first = int.Parse(m.Groups["abs"].Value, CultureInfo.InvariantCulture);
        if (first == 0 || (first is >= 1900 and <= 2099 && !m.Groups["version"].Success && !m.Groups["end"].Success)) return null;
        // A year after the number makes it a movie or a dated title ("Title - 10 Years 2019 1080p"), not an episode.
        if (YearRegex().IsMatch(text[(m.Index + m.Length)..])) return null;
        var numbers = new List<int> { first };
        if (m.Groups["end"].Success)
        {
            var end = int.Parse(m.Groups["end"].Value, CultureInfo.InvariantCulture);
            for (var e = first + 1; e <= end && e - first < 500; e++) numbers.Add(e);
        }

        return (m.Index, numbers);
    }

    /// <summary>
    /// Absolute episode numbers in the name of a file Krakarr itself named by them ("Show - 014 - Title", "Show - 014-015 - Title").
    /// The number is known to be an episode, so unlike in release names a year may follow it, it may look like a year, and a
    /// title starting with a number ("Show - 014 - 24 Hours") is no range. Empty when there is none.
    /// </summary>
    public static IReadOnlyList<int> AbsoluteEpisodesOfNamedFile(string fileName)
    {
        var m = NamedAbsoluteRegex().Match(StripExtension(fileName.Trim()));
        if (!m.Success || m.Index == 0) return [];
        var first = int.Parse(m.Groups["abs"].Value, CultureInfo.InvariantCulture);
        var last = m.Groups["end"].Success ? int.Parse(m.Groups["end"].Value, CultureInfo.InvariantCulture) : first;
        return first == 0 || last < first || last - first >= 500 ? [] : Enumerable.Range(first, last - first + 1).ToList();
    }

    /// <summary>
    /// Air date in the name of a daily show: year first ("2024 03 15") or day first ("15-03-2024"), two digits each for day and
    /// month. Month-first dates are not read: most could be either. Index is where the date starts.
    /// </summary>
    private static (int Index, DateOnly Date)? ParseAirDate(string text)
    {
        foreach (Match m in AirDateRegex().Matches(text))
        {
            var written = $"{m.Groups["year"].Value}-{m.Groups["month"].Value}-{m.Groups["day"].Value}";
            if (DateOnly.TryParseExact(written, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return (m.Index, date);
        }

        return null;
    }

    /// <summary>Title, and the year after it when there is one, of the text before the episode number or air date.</summary>
    private static (string? Title, int? Year) ParseTitleBefore(string before)
    {
        int? year = null;
        var ym = YearRegex().Match(before);
        if (ym.Success && ym.Index > 0)
        {
            year = int.Parse(ym.Groups["year"].Value, CultureInfo.InvariantCulture);
            before = before[..ym.Index];
        }

        var cleaned = CleanTitle(before);
        return (cleaned.Length > 0 ? cleaned : null, year);
    }

    private static int ResolutionIn(string text)
    {
        if (R2160().IsMatch(text)) return 2160;
        if (R1080().IsMatch(text)) return 1080;
        if (R720().IsMatch(text)) return 720;
        if (R576().IsMatch(text)) return 576;
        if (R480().IsMatch(text)) return 480;
        return 0;
    }

    private static QualitySource ParseSource(string text)
    {
        if (RemuxRegex().IsMatch(text)) return QualitySource.Remux;
        if (BlurayRegex().IsMatch(text)) return QualitySource.Bluray;
        if (WebRipRegex().IsMatch(text)) return QualitySource.WebRip;
        if (WebDlRegex().IsMatch(text)) return QualitySource.WebDl;
        if (HdtvRegex().IsMatch(text)) return QualitySource.Tv;
        if (CamRegex().IsMatch(text)) return QualitySource.Cam;
        if (TelesyncRegex().IsMatch(text)) return QualitySource.Telesync;
        if (TelecineRegex().IsMatch(text)) return QualitySource.Telecine;
        if (WorkprintRegex().IsMatch(text)) return QualitySource.Workprint;
        if (DvdRegex().IsMatch(text)) return QualitySource.Dvd;
        return QualitySource.Unknown;
    }

    private static string? ParseReleaseGroup(string title)
    {
        var m = ReleaseGroupRegex().Match(title);
        if (!m.Success)
        {
            return null;
        }

        var group = m.Groups["group"].Value;
        return InvalidGroupRegex().IsMatch(group) ? null : group;
    }

    private static string CleanTitle(string raw)
    {
        var t = raw.Trim(' ', '-', '(', '[', ')', ']', ':');
        t = MultiSpace().Replace(t, " ");
        return t.Trim();
    }

    private static readonly Dictionary<string, string> LanguageTokens = MediaLanguages.All
        .SelectMany(l => l.Tokens.Select(t => (Token: t, l.Code)))
        .ToDictionary(x => x.Token, x => x.Code, StringComparer.OrdinalIgnoreCase);

    // Subtitle tags ("ENG SUBS", "SUB ITA") name the subtitles, not the audio, so they are skipped.
    private const string NotSubtitles = @"(?<!\bsubs? )(?<!\bsubbed )";
    private const string NotFollowedBySubtitles = @"(?! ?(?:sub|subs|subbed|subtitles?|subtitulado)(?![a-z0-9]))";

    private static readonly Regex LanguageRegex = new(
        NotSubtitles + "(?<![a-z0-9])(?:"
        + string.Join('|', LanguageTokens.Keys.OrderByDescending(t => t.Length).Select(Regex.Escape))
        + ")(?![a-z0-9])" + NotFollowedBySubtitles,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        // The tokens come from MediaLanguages and are escaped, so this never trips; it caps a release name gone wrong.
        TimeSpan.FromSeconds(1));

    [GeneratedRegex(NotSubtitles + @"(?<![a-z0-9])(?:multi|dual(?: audio)?)(?![a-z0-9])" + NotFollowedBySubtitles, RegexOptions.IgnoreCase)]
    private static partial Regex MultiLanguageRegex();

    [GeneratedRegex(@"^(?:\[[^\]]*\]\s*)+")]
    private static partial Regex LeadingTag();

    [GeneratedRegex(@"\s-\s(?<abs>\d{2,4})(?<version>v\d)?(?:\s?-\s?(?<end>\d{2,4})(?:v\d)?)?(?=\s|$|[\[\(])")]
    private static partial Regex AbsoluteEpisodeRegex();

    [GeneratedRegex(@"\s-\s(?<abs>\d{2,4})(?:-(?<end>\d{2,4}))?(?=\s|$|[\[\(])")]
    private static partial Regex NamedAbsoluteRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<year>(?:19|20)\d{2})(?<s>[ -])(?<month>\d{2})\k<s>(?<day>\d{2})|(?<day>\d{2})(?<s>[ -])(?<month>\d{2})\k<s>(?<year>(?:19|20)\d{2}))(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex AirDateRegex();

    [GeneratedRegex(@"^\[(?<group>[^\]]{1,40})\]")]
    private static partial Regex FansubGroup();

    [GeneratedRegex(@"[._]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"(?<![a-z0-9])(?:x ?265|h ?265|hevc)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CodecX265();

    [GeneratedRegex(@"(?<![a-z0-9])(?:x ?264|h ?264|avc)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CodecX264();

    [GeneratedRegex(@"(?<![a-z0-9])(?:xvid|divx)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CodecXvid();

    [GeneratedRegex(@"(?<![a-z0-9])av1(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CodecAv1();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();

    [GeneratedRegex(@"(?<![a-z0-9])[\(\[]?(?<year>(?:19|20)\d{2})[\)\]]?(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:2160p|1080[pi]|720p|576p|480p|4k|uhd|bluray|blu-ray|web-?dl|webrip|web|hdtv|dvdrip|bdrip|brrip|remux|x264|x265|h ?26[45]|hevc|proper[2-9]?|repack[2-9]?|rerip[2-9]?|internal|multi|complete)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex TechnicalTokenRegex();

    [GeneratedRegex(@"(?<![a-z0-9])S(?<season>\d{1,2})(?:\s?E(?<episode>\d{1,3}))+(?:-E?(?<rangeEnd>\d{1,3}))?(?![0-9])|(?<![a-z0-9])(?<season>\d{1,2})x(?<episode>\d{2,3})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:S(?<season>\d{1,2})|Season\s?(?<season>\d{1,2}))(?![0-9e])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonPackRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:2160p|4k|uhd)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex R2160();

    [GeneratedRegex(@"(?<![a-z0-9])1080[pi](?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex R1080();

    [GeneratedRegex(@"(?<![a-z0-9])720p(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex R720();

    [GeneratedRegex(@"(?<![a-z0-9])576p(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex R576();

    [GeneratedRegex(@"(?<![a-z0-9])480p(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex R480();

    [GeneratedRegex(@"(?<![a-z0-9])(?:remux|bdremux)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex RemuxRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:blu-?ray|bdrip|brrip|bd25|bd50|bluray\d*)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex BlurayRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:web-?rip|webrip\d*)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex WebRipRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:web-?dl|webdl|web|amzn|nf|dsnp|hmax|atvp|itunes)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex WebDlRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:hdtv|pdtv|sdtv|dsr|tvrip|hdtvrip)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex HdtvRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:cam|camrip|hdcam|cam-rip)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CamRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:ts|telesync|hdts|hd-ts|pdvd|tsrip)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex TelesyncRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:tc|telecine|hdtc)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex TelecineRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:workprint|wp)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex WorkprintRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:dvd|dvdrip|dvd5|dvd9|dvdr|xvid|divx|ntsc|pal)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex DvdRegex();

    [GeneratedRegex(@"(?<![a-z0-9])proper[2-9]?(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex ProperRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:repack|rerip)[2-9]?(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex RepackRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?<real>real )?(?:proper|repack|rerip)(?<number>[2-9])?(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex RevisionRegex();

    [GeneratedRegex(@"-(?<group>[a-z0-9]+)(?:\[[^\]]*\])?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseGroupRegex();

    [GeneratedRegex(@"^(?:\d{3,4}p|x26[45]|h26[45]|hevc|dl|web|rip|hd|sd|\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex InvalidGroupRegex();
}
