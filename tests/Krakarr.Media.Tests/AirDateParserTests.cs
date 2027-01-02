using Krakarr.Media.Parsing;

namespace Krakarr.Media.Tests;

/// <summary>Daily shows, named by air date instead of season and episode.</summary>
public class AirDateParserTests
{
    [Theory]
    [InlineData("Show.2024.03.15.Guest.Name.720p.WEB.h264-GRP", "Show", "2024-03-15", "GRP")]
    [InlineData("The Late Show 15-03-2024 1080p WEB-DL", "The Late Show", "2024-03-15", null)]
    [InlineData("Show.15-03-2024.mkv", "Show", "2024-03-15", null)]
    [InlineData("Show - 2024-03-15 - Guest [WEBDL-1080p].mkv", "Show", "2024-03-15", null)]
    [InlineData("Show (2024-03-15) 720p", "Show", "2024-03-15", null)]
    [InlineData("Show.2015.2024.03.15.2160p.WEB-GRP", "Show", "2024-03-15", "GRP")]
    [InlineData("2024-03-15 - Guest.mkv", null, "2024-03-15", null)] // inside a series folder
    public void Parses_air_dates(string name, string? title, string date, string? group)
    {
        var parsed = ReleaseParser.Parse(name);
        Assert.Equal(title, parsed.Title);
        Assert.Equal(DateOnly.ParseExact(date, "yyyy-MM-dd"), parsed.AirDate);
        Assert.Equal(group, parsed.ReleaseGroup);
        Assert.True(parsed.IsDaily);
        Assert.False(parsed.IsEpisode || parsed.IsSeasonPack || parsed.IsAbsolute);
    }

    [Fact]
    public void The_date_is_not_the_year_of_the_series()
    {
        Assert.Null(ReleaseParser.Parse("Show.2024.03.15.720p").Year);
        Assert.Equal(2015, ReleaseParser.Parse("Show.2015.2024.03.15.720p").Year);
        var named = ReleaseParser.Parse("Show - 2024-03-15 - S29E20 - Guest.mkv");
        Assert.Equal(("Show", null, 29, 20), (named.Title, named.Year, named.SeasonNumber, Assert.Single(named.EpisodeNumbers)));
    }

    [Theory]
    [InlineData("Show.S02E05.2024.03.15.720p")] // season numbering wins
    [InlineData("Show.03-25-2024.720p")] // month first: no such day, so no guess either
    [InlineData("Show.2024.02.30.720p")]
    [InlineData("Fahrenheit.9.11.2004.1080p")]
    [InlineData("Movie.2024.1080p.BluRay.x264-GRP")]
    [InlineData("2001.A.Space.Odyssey.1968.2160p")]
    [InlineData("[SubsPlease] Show - 12 (1080p)")]
    public void Ignores_what_is_no_air_date(string name) => Assert.Null(ReleaseParser.Parse(name).AirDate);
}
