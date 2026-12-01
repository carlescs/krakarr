using Krakarr.Media.Parsing;

namespace Krakarr.Media.Tests;

/// <summary>Anime-style names that number episodes absolutely ("Show - 1071") instead of by season.</summary>
public class AbsoluteEpisodeParserTests
{
    [Theory]
    [InlineData("[SubsPlease] One Piece - 1071 (1080p) [8D6B9B7A].mkv", "One Piece", new[] { 1071 }, "SubsPlease")]
    [InlineData("[Erai-raws] Sousou no Frieren - 05 [1080p][Multiple Subtitle][ABCD1234].mkv", "Sousou no Frieren", new[] { 5 }, "Erai-raws")]
    [InlineData("[Judas] Jujutsu Kaisen - 24v2 [1080p][HEVC x265 10bit].mkv", "Jujutsu Kaisen", new[] { 24 }, "Judas")]
    [InlineData("[Group] Bleach - 01-12 [BD 1080p]", "Bleach", new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, "Group")]
    [InlineData("Naruto Shippuden - 500 [720p]", "Naruto Shippuden", new[] { 500 }, null)]
    public void Parses_absolute_episode_numbers(string name, string title, int[] numbers, string? group)
    {
        var parsed = ReleaseParser.Parse(name);
        Assert.Equal(title, parsed.Title);
        Assert.Equal(numbers, parsed.AbsoluteEpisodeNumbers);
        Assert.Null(parsed.SeasonNumber);
        Assert.True(parsed.IsAbsolute);
        Assert.Equal(group, parsed.ReleaseGroup);
    }

    [Theory]
    // Season numbering wins: absolute numbers are only read without it.
    [InlineData("[SubsPlease] Show S02E05 - 17 (1080p)")]
    // Movies and dated titles: a year after the number, or a year as the number.
    [InlineData("Title - 10 Years 2019 1080p BluRay x264-GRP")]
    [InlineData("Doctor Who - 2005 Christmas Special 720p")]
    [InlineData("The.Matrix.1999.1080p.BluRay.x264-SPARKS")]
    [InlineData("Movie Title - 720p WEB-DL")]
    public void Leaves_other_names_alone(string name)
    {
        Assert.Empty(ReleaseParser.Parse(name).AbsoluteEpisodeNumbers);
    }
}
