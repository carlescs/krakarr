using Krakarr.Core.Domain;
using static Krakarr.Series.Tests.TestData;

namespace Krakarr.Series.Tests;

public class SeriesNamingTests
{
    [Fact]
    public void Builds_folders_and_file_names()
    {
        var s = new Core.Domain.Series { Title = "Breaking Bad", Year = 2008, Path = "/tv", TmdbId = 1396, TvdbId = 81189 };
        Assert.Equal("Breaking Bad (2008)", SeriesNaming.BuildSeriesFolder(s, "{Series Title} ({Series Year})"));
        Assert.Equal("Season 03", SeriesNaming.BuildSeasonFolder(3, "Season {Season}"));
        Assert.Equal("Specials", SeriesNaming.BuildSeasonFolder(0, "Season {Season}"));

        var eps = new List<Episode>
        {
            new() { SeasonNumber = 3, EpisodeNumber = 7, Title = "One Minute" },
            new() { SeasonNumber = 3, EpisodeNumber = 6, Title = "Sunset" },
        };
        Assert.Equal("Breaking Bad - S03E06-E07 - Sunset + One Minute [Bluray-1080p].mkv",
            SeriesNaming.BuildEpisodeFileName(s, eps, Qualities.Bluray1080, "GRP", "{Series Title} - S{Season}E{Episode} - {Episode Title} [{Quality}]", ".MKV"));
    }

    [Fact]
    public void Continuous_series_name_files_by_absolute_number()
    {
        var s = new Core.Domain.Series { Title = "Show", Path = "/tv", ContinuousNumbering = true };
        var media = new Core.Configuration.MediaManagementSettings();
        static Episode E(int season, int number, int? absolute, string title) =>
            new() { SeasonNumber = season, EpisodeNumber = number, AbsoluteNumber = absolute, Title = title };
        string Name(params Episode[] episodes) => SeriesNaming.BuildEpisodeFileName(s, episodes, Qualities.WebDl1080, null, media, ".mkv");

        Assert.Equal("Show - 014 - One [WEBDL-1080p].mkv", Name(E(2, 1, 14, "One")));
        Assert.Equal("Show - 014-015 - One + Two [WEBDL-1080p].mkv", Name(E(2, 2, 15, "Two"), E(2, 1, 14, "One")));
        Assert.Equal("Show - 1071 - One [WEBDL-1080p].mkv", Name(E(21, 1, 1071, "One")));
        // No running number to use: season and episode, as before.
        Assert.Equal("Show - S00E01 - Extra [WEBDL-1080p].mkv", Name(E(0, 1, 1, "Extra")));
        Assert.Equal("Show - S02E01 - One [WEBDL-1080p].mkv", Name(E(2, 1, null, "One")));
        Assert.Equal("Show - S02E01-E03 - One + Three [WEBDL-1080p].mkv", Name(E(2, 1, 14, "One"), E(2, 3, 16, "Three")));

        s.ContinuousNumbering = false;
        Assert.Equal("Show - S02E01 - One [WEBDL-1080p].mkv", Name(E(2, 1, 14, "One")));
    }

    [Fact]
    public void Daily_series_name_files_by_air_date()
    {
        var s = new Core.Domain.Series { Title = "Show", Year = 2020, Path = "/tv/show", Numbering = EpisodeNumbering.Daily };
        var media = new Krakarr.Core.Configuration.MediaManagementSettings { DailyEpisodeFileFormat = "{Series Title} - {Air Date} - {Episode Title}", EpisodeFileFormat = "{Series Title} - S{Season}E{Episode}" };
        static Episode E(int number, int? day) => new() { SeasonNumber = 1, EpisodeNumber = number, Title = $"E{number}", AirDate = day is { } d ? new DateOnly(2024, 3, d) : null };
        string Name(params Episode[] episodes) => SeriesNaming.BuildEpisodeFileName(s, episodes, Qualities.WebDl1080, null, media, ".mkv");

        Assert.Equal("Show - 2024-03-05 - E1.mkv", Name(E(1, 5)));
        Assert.Equal("Show - 2024-03-05 - E1 + E2.mkv", Name(E(1, 5), E(2, 5)));
        // No date, or several: the season format.
        Assert.Equal("Show - S01E01.mkv", Name(E(1, null)));
        Assert.Equal("Show - S01E01-E02.mkv", Name(E(1, 5), E(2, 6)));
        s.Numbering = EpisodeNumbering.Standard;
        Assert.Equal("Show - S01E01.mkv", Name(E(1, 5)));
    }

    [Theory]
    [InlineData("{Series Title} - {Air Date} - {Episode Title}", true)]
    [InlineData("{Series Title} - S{Season}E{Episode}", true)]
    [InlineData("{Series Title} - {Air Date} - S{Season}E{Episode} - {Episode Title} [{Quality}]", true)]
    [InlineData("{Series Title} - {Episode Title}", false)]
    [InlineData("{Series Title}x{Air Date}x", false)]
    [InlineData("", false)]
    public void Daily_formats_must_be_readable_again(string format, bool valid) =>
        Assert.Equal(valid, SeriesNaming.DailyFormatProblem(format) is null);

    [Theory]
    [InlineData("{Series Title} - {Absolute Episode} - {Episode Title}", true)]
    [InlineData("{Series Title} - S{Season}E{Episode} - {Absolute Episode} [{Quality}]", true)]
    [InlineData("{Series Title} - {Absolute Episode}", true)]
    [InlineData("{Series Title} - {Episode Title}", false)]
    [InlineData("{Series Title} {Absolute Episode}", false)]
    [InlineData("", false)]
    public void Continuous_format_must_be_readable_again(string format, bool valid) =>
        Assert.Equal(valid, SeriesNaming.ContinuousFormatProblem(format) is null);

    [Fact]
    public void Does_not_repeat_year_already_in_title()
    {
        var s = new Core.Domain.Series { Title = "Doctor Who (2005)", Year = 2005, Path = "/tv" };
        Assert.Equal("Doctor Who (2005)", SeriesNaming.BuildSeriesFolder(s, "{Series Title} ({Series Year})"));
        Assert.Equal("Doctor Who", SeriesNaming.BaseTitle(s.Title));
    }

    [Fact]
    public void Formats_episode_codes()
    {
        Assert.Equal("S01E02E03", SeriesNaming.EpisodeCode(1, [3, 2]));
        var s = Office();
        Assert.Equal("S01E01E02, S02E01", SeriesService.Codes(s.Episodes.Where(e => (e.SeasonNumber, e.EpisodeNumber) is (1, 1) or (1, 2) or (2, 1))));
    }

    [Theory]
    [InlineData(MonitorMode.All, new[] { "1x1", "1x5", "2x1" }, new string[0])]
    [InlineData(MonitorMode.Future, new[] { "1x5" }, new[] { "1x1", "2x1" })]
    [InlineData(MonitorMode.FirstSeason, new[] { "1x1", "1x5" }, new[] { "2x1" })]
    [InlineData(MonitorMode.LatestSeason, new[] { "2x1" }, new[] { "1x1" })]
    [InlineData(MonitorMode.None, new string[0], new[] { "1x1", "2x1" })]
    public void Applies_monitor_modes(MonitorMode mode, string[] monitored, string[] unmonitored)
    {
        var s = Office();
        SeriesService.ApplyMonitorMode(s, mode, Today);
        Episode E(string code) => s.Episodes.Single(e => $"{e.SeasonNumber}x{e.EpisodeNumber}" == code);
        Assert.All(monitored, c => Assert.True(E(c).Monitored, c));
        Assert.All(unmonitored, c => Assert.False(E(c).Monitored, c));
        Assert.False(s.Episodes.Single(e => e.SeasonNumber == 0).Monitored); // specials never auto-monitored
        Assert.False(s.Seasons.Single(x => x.SeasonNumber == 0).Monitored);
    }
}
