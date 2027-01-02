using Krakarr.Core.Domain;
using Krakarr.Media.Parsing;
using Krakarr.Series.LibraryImport;
using static Krakarr.Series.Tests.TestData;

namespace Krakarr.Series.Tests;

/// <summary>Series with daily numbering (their own or their library's) map releases like "Show 2024-03-15" by air date.</summary>
public class DailyDecisionTests
{
    private static readonly DateOnly Aired = Today.AddDays(-10);

    private static string Dated(DateOnly date) => $"Late.Show.{date:yyyy.MM.dd}.Guest.Name.1080p.WEB-DL.H264-GRP";

    /// <summary>"Late Show" season 29: three episodes aired 10, 9 and 8 days ago, two more on one day, one tomorrow, and a special.</summary>
    private static Core.Domain.Series LateShow(EpisodeNumbering numbering = EpisodeNumbering.Daily, EpisodeNumbering library = EpisodeNumbering.Standard)
    {
        var series = new Core.Domain.Series
        {
            Id = 8, Title = "Late Show", Year = 1996, Path = "/media/tv/Late Show", QualityProfileId = 1, QualityProfile = Hd1080, Numbering = numbering,
            Library = new Library { Id = 2, Name = "Series", MediaType = MediaType.Series, DefaultNumbering = library },
        };
        DateOnly[] dates = [Aired, Aired.AddDays(1), Aired.AddDays(2), Aired.AddDays(3), Aired.AddDays(3), Today.AddDays(1)];
        for (var i = 0; i < dates.Length; i++)
        {
            series.Episodes.Add(new Episode { Id = i + 1, SeriesId = 8, SeasonNumber = 29, EpisodeNumber = i + 1, AirDate = dates[i], Monitored = true, Title = $"Guest {i + 1}" });
        }

        series.Episodes.Add(new Episode { Id = 20, SeriesId = 8, SeasonNumber = 0, EpisodeNumber = 1, AirDate = Aired, Monitored = true });
        return series;
    }

    private static EpisodeDecision Eval(Core.Domain.Series s, string title, SearchScope? scope = null) =>
        EpisodeDecisionEngine.Evaluate(s, Hd1080, Release(title), scope, requireMonitored: true, Today);

    [Theory]
    [InlineData(EpisodeNumbering.Daily, EpisodeNumbering.Standard)]
    [InlineData(EpisodeNumbering.Library, EpisodeNumbering.Daily)]
    public void Maps_air_dates_to_episodes(EpisodeNumbering numbering, EpisodeNumbering library)
    {
        var series = LateShow(numbering, library);
        var decision = Eval(series, Dated(Aired), new SearchScope(29, new HashSet<int> { 1 }));
        Assert.True(decision.Approved, string.Join(", ", decision.Rejections));
        Assert.Equal([1], decision.Episodes.Select(e => e.Id)); // not the special of that day

        var numbered = Eval(series, "Late.Show.S29E02.1080p.WEB-DL.H264-GRP");
        Assert.True(numbered.Approved, string.Join(", ", numbered.Rejections));
        Assert.Equal([2], numbered.Episodes.Select(e => e.Id));
    }

    [Fact]
    public void Rejects_dates_that_name_no_single_aired_episode()
    {
        var series = LateShow();
        Assert.Contains($"No episode aired on {Aired.AddDays(-1):yyyy-MM-dd}", Eval(series, Dated(Aired.AddDays(-1))).Rejections);
        Assert.Contains($"2 episodes aired on {Aired.AddDays(3):yyyy-MM-dd}", Eval(series, Dated(Aired.AddDays(3))).Rejections);
        Assert.Contains(Eval(series, Dated(Today.AddDays(1))).Rejections, r => r.StartsWith("Not aired yet"));
        Assert.Contains("Wrong season (29 instead of 28)", Eval(series, Dated(Aired), new SearchScope(28, null)).Rejections);
        Assert.Contains("Does not contain the requested episode", Eval(series, Dated(Aired), new SearchScope(29, new HashSet<int> { 2 })).Rejections);
        Assert.Contains(Eval(series, Dated(Aired).Replace("Late", "Early")).Rejections, r => r.StartsWith("Series mismatch"));
    }

    [Theory]
    [InlineData(EpisodeNumbering.Standard)]
    [InlineData(EpisodeNumbering.Absolute)]
    public void Other_numberings_ignore_air_dates(EpisodeNumbering numbering)
    {
        var decision = Eval(LateShow(numbering, EpisodeNumbering.Daily), Dated(Aired));
        Assert.Equal(["Named by air date: the series' episode numbering is not Daily"], decision.Rejections);
        Assert.Empty(EpisodeDecisionEngine.MapEpisodes(LateShow().Episodes, ReleaseParser.Parse(Dated(Aired)), Today, numbering));
    }

    [Fact]
    public void Searches_episodes_by_date_and_seasons_by_year()
    {
        var series = LateShow();
        series.Episodes[0].AirDate = new DateOnly(Today.Year - 1, 12, 31);
        var episode = SeriesService.Criteria(series, null, series.Episodes[1]);
        Assert.Equal((Aired.AddDays(1), 29, 2), (episode.AirDate, episode.Season, episode.Episode));
        Assert.Empty(episode.AirYears);

        var season = SeriesService.Criteria(series, 29, null);
        Assert.Null(season.AirDate);
        Assert.Equal([Today.Year, Today.Year - 1], season.AirYears.Where(y => y <= Today.Year));

        series.Numbering = EpisodeNumbering.Standard;
        Assert.Null(SeriesService.Criteria(series, null, series.Episodes[1]).AirDate);
        Assert.Empty(SeriesService.Criteria(series, 29, null).AirYears);
    }

    [Fact]
    public void Library_scans_map_dated_files()
    {
        var series = LateShow();
        string F(string name) => Path.Combine(series.Path, "Season 29", name);
        Assert.Equal([2], SeriesLibraryImport.MatchEpisodes(series, F($"{Aired.AddDays(1):yyyy-MM-dd} - Guest.mkv")).Episodes!.Select(e => e.Id));
        Assert.Equal([2], SeriesLibraryImport.MatchEpisodes(series, F($"Late Show {Aired.AddDays(1):dd-MM-yyyy}.mkv")).Episodes!.Select(e => e.Id));
        Assert.Equal($"2 episodes aired on {Aired.AddDays(3):yyyy-MM-dd}", SeriesLibraryImport.MatchEpisodes(series, F(Dated(Aired.AddDays(3)) + ".mkv")).Problem);

        series.Numbering = EpisodeNumbering.Standard;
        Assert.Equal("no episode number", SeriesLibraryImport.MatchEpisodes(series, F(Dated(Aired) + ".mkv")).Problem);
    }

    [Fact]
    public void Files_named_by_the_default_format_are_recognized_even_on_days_with_two_episodes()
    {
        var series = LateShow();
        foreach (var episode in series.Episodes)
        {
            var name = SeriesNaming.BuildEpisodeFileName(series, [episode], Qualities.WebDl1080, null, new Krakarr.Core.Configuration.MediaManagementSettings(), ".mkv");
            Assert.StartsWith($"Late Show - {episode.AirDate:yyyy-MM-dd} - S", name);
            Assert.Equal([episode], SeriesLibraryImport.MatchEpisodes(series, Path.Combine(series.Path, name)).Episodes);
        }
    }
}
