using System.Globalization;
using System.Text.RegularExpressions;

namespace Krakarr.Media.Parsing;

public sealed record ParsedFolder
{
    public required string Title { get; init; }
    public int? Year { get; init; }
    public int? TmdbId { get; init; }
    public string? ImdbId { get; init; }
    public int? TvdbId { get; init; }
    public bool HasId => TmdbId is not null || ImdbId is not null || TvdbId is not null;
}

/// <summary>Reads title, year and optional ids from library folder names ("The Matrix (1999) {tmdb-603}").</summary>
public static partial class FolderNameParser
{
    /// <summary>Plex / Jellyfin / Radarr id tags: {tmdb-603}, [tmdbid-603], {imdb-tt0133093}, [tvdbid-81189] ...</summary>
    private static (int? Tmdb, int? Tvdb, string? Imdb) IdTags(string name)
    {
        int? tmdb = null, tvdb = null;
        string? imdb = null;
        foreach (Match m in IdTag().Matches(name))
        {
            var value = m.Groups["value"].Value;
            switch (m.Groups["kind"].Value.ToLowerInvariant())
            {
                case "tmdb" or "tmdbid": tmdb ??= int.Parse(value, CultureInfo.InvariantCulture); break;
                case "tvdb" or "tvdbid": tvdb ??= int.Parse(value, CultureInfo.InvariantCulture); break;
                case "imdb" or "imdbid": imdb ??= value.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? value.ToLowerInvariant() : "tt" + value; break;
            }
        }

        return (tmdb, tvdb, imdb);
    }

    /// <summary>"Title (Year)", a release-style name (The.Matrix.1999.1080p.BluRay-GRP), or just a title.</summary>
    private static (string Title, int? Year) TitleAndYear(string name)
    {
        var paren = TitleWithYear().Match(name);
        if (paren.Success)
        {
            return (paren.Groups["title"].Value, int.Parse(paren.Groups["year"].Value, CultureInfo.InvariantCulture));
        }

        if (name.Contains('.') || name.Contains('_') || ReleaseParser.ParseQuality(name).Id != 0)
        {
            var parsed = ReleaseParser.Parse(name);
            return (parsed.Title ?? name, parsed.Year);
        }

        return (name, null);
    }

    public static ParsedFolder Parse(string folderName)
    {
        var name = folderName.Trim();
        var (tmdb, tvdb, imdb) = IdTags(name);
        name = Spaces().Replace(IdTag().Replace(name, " "), " ").Trim();
        var (title, year) = TitleAndYear(name);
        title = Spaces().Replace(title.Replace('_', ' '), " ").Trim(' ', '-', '.');
        return new ParsedFolder { Title = title.Length > 0 ? title : folderName, Year = year, TmdbId = tmdb, ImdbId = imdb, TvdbId = tvdb };
    }

    [GeneratedRegex(@"[\{\[]\s*(?<kind>tmdbid|tmdb|tvdbid|tvdb|imdbid|imdb)\s*[-=]\s*(?<value>(?:tt)?\d+)\s*[\}\]]", RegexOptions.IgnoreCase)]
    private static partial Regex IdTag();

    [GeneratedRegex(@"^(?<title>.+?)\s*[\(\[](?<year>(?:19|20)\d{2})[\)\]]")]
    private static partial Regex TitleWithYear();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}
