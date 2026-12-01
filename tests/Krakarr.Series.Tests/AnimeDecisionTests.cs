using Krakarr.Core.Domain;
using Krakarr.Media.Parsing;
using static Krakarr.Series.Tests.TestData;

namespace Krakarr.Series.Tests;

/// <summary>Series numbered absolutely (by their library or their own setting) map releases like "Show - 05".</summary>
public class AnimeDecisionTests
{
    /// <summary>"Frieren": season 1 with episodes 1-4 aired (absolute 1-4), season 2 episode 1 aired (absolute 5), one special.</summary>
    private static Core.Domain.Series Frieren(bool anime = true, EpisodeNumbering numbering = EpisodeNumbering.Library)
    {
        var series = new Core.Domain.Series
        {
            Id = 7, Title = "Sousou no Frieren", Numbering = numbering, Year = 2023, Path = "/media/anime/Frieren", QualityProfileId = 1, QualityProfile = Hd1080,
            LibraryId = anime ? 3 : Library.SeededSeries,
            Library = new Library
            {
                Id = anime ? 3 : Library.SeededSeries, Name = anime ? "Anime" : "Series", MediaType = MediaType.Series,
                DefaultNumbering = anime ? EpisodeNumbering.Absolute : EpisodeNumbering.Standard, SearchCategories = anime ? [5070] : [],
            },
        };
        var id = 1;
        var absolute = 0;
        void Add(int s, int e) => series.Episodes.Add(new Episode
        {
            Id = id++, SeriesId = 7, SeasonNumber = s, EpisodeNumber = e, AirDate = Today.AddDays(-100 + id), Monitored = true,
            AbsoluteNumber = s > 0 ? ++absolute : null,
        });
        for (var e = 1; e <= 4; e++) Add(1, e);
        Add(2, 1);
        Add(0, 1);
        return series;
    }

    private static EpisodeDecision Eval(Core.Domain.Series s, string title, SearchScope? scope = null) =>
        EpisodeDecisionEngine.Evaluate(s, Hd1080, s.Episodes, Release(title), scope, requireMonitored: true, Today);

    [Fact]
    public void Maps_absolute_numbers_for_anime_libraries()
    {
        var single = Eval(Frieren(), "[SubsPlease] Sousou no Frieren - 05 (1080p) [ABCD1234].mkv");
        Assert.True(single.Approved, string.Join(", ", single.Rejections));
        Assert.Equal([(2, 1)], single.Episodes.Select(e => (e.SeasonNumber, e.EpisodeNumber)));

        var batch = Eval(Frieren(), "[Group] Sousou no Frieren - 02-04 [WEB 1080p]");
        Assert.True(batch.Approved, string.Join(", ", batch.Rejections));
        Assert.Equal([2, 3, 4], batch.Episodes.Select(e => e.EpisodeNumber));
    }

    [Fact]
    public void Rejects_unknown_absolute_numbers_and_other_series()
    {
        Assert.Contains("Unknown absolute episode 40", Eval(Frieren(), "[SubsPlease] Sousou no Frieren - 40 (1080p)").Rejections);
        Assert.Contains(Eval(Frieren(), "[SubsPlease] One Piece - 05 (1080p)").Rejections, r => r.StartsWith("Series mismatch"));
    }

    [Fact]
    public void Scope_checks_the_season_of_the_mapped_episodes()
    {
        var series = Frieren();
        var wanted = series.Episodes.First(e => e.SeasonNumber == 1 && e.EpisodeNumber == 2);
        var ok = Eval(series, "[SubsPlease] Sousou no Frieren - 02 (1080p)", new SearchScope(1, new HashSet<int> { wanted.Id }));
        Assert.True(ok.Approved, string.Join(", ", ok.Rejections));
        var wrongSeason = Eval(series, "[SubsPlease] Sousou no Frieren - 05 (1080p)", new SearchScope(1, null));
        Assert.Contains("Wrong season (2 instead of 1)", wrongSeason.Rejections);
    }

    [Fact]
    public void Other_libraries_ignore_absolute_numbers()
    {
        var decision = Eval(Frieren(anime: false), "[SubsPlease] Sousou no Frieren - 05 (1080p)");
        Assert.Contains("Not a TV episode or season release", decision.Rejections);
        Assert.Empty(decision.Episodes);
    }

    [Fact]
    public void Season_numbering_still_works_in_anime_libraries()
    {
        var decision = Eval(Frieren(), "Sousou.no.Frieren.S01E03.1080p.WEB-DL.AAC2.0.H.264-VARYG");
        Assert.True(decision.Approved, string.Join(", ", decision.Rejections));
        Assert.Equal([(1, 3)], decision.Episodes.Select(e => (e.SeasonNumber, e.EpisodeNumber)));
    }

    [Fact]
    public void Manual_downloads_map_absolute_numbers_only_when_asked()
    {
        var series = Frieren();
        var parsed = ReleaseParser.Parse("[SubsPlease] Sousou no Frieren - 04 (1080p)");
        Assert.Equal([4], EpisodeDecisionEngine.MapEpisodes(series.Episodes, parsed, Today, absoluteNumbering: true).Select(e => e.EpisodeNumber));
        Assert.Empty(EpisodeDecisionEngine.MapEpisodes(series.Episodes, parsed, Today));
    }

    [Fact]
    public void Searches_the_library_categories_and_the_absolute_number()
    {
        var series = Frieren();
        var episode = series.Episodes.First(e => e.AbsoluteNumber == 5);
        var criteria = SeriesService.Criteria(series, null, episode);
        Assert.Equal([5070], criteria.ExtraCategories);
        Assert.Equal(5, criteria.AbsoluteEpisode);
        Assert.Equal((2, 1), (criteria.Season, criteria.Episode));

        var plain = SeriesService.Criteria(Frieren(anime: false), null, episode);
        Assert.Empty(plain.ExtraCategories);
        Assert.Null(plain.AbsoluteEpisode);
    }

    [Fact]
    public void A_series_can_override_its_library_numbering()
    {
        // Absolute in a regular library: absolute numbers map; the categories stay the library's.
        var absolute = Frieren(anime: false, numbering: EpisodeNumbering.Absolute);
        var decision = Eval(absolute, "[SubsPlease] Sousou no Frieren - 05 (1080p)");
        Assert.True(decision.Approved, string.Join(", ", decision.Rejections));
        var criteria = SeriesService.Criteria(absolute, null, absolute.Episodes.First(e => e.AbsoluteNumber == 5));
        Assert.Empty(criteria.ExtraCategories);
        Assert.Equal(5, criteria.AbsoluteEpisode);

        // Standard in an anime library: absolute numbers are ignored, the library's categories are still searched.
        var standard = Frieren(anime: true, numbering: EpisodeNumbering.Standard);
        Assert.Contains("Not a TV episode or season release", Eval(standard, "[SubsPlease] Sousou no Frieren - 05 (1080p)").Rejections);
        Assert.True(Eval(standard, "Sousou.no.Frieren.S02E01.1080p.WEB-DL.AAC2.0.H.264-VARYG").Approved);
        var standardCriteria = SeriesService.Criteria(standard, null, standard.Episodes.First(e => e.AbsoluteNumber == 5));
        Assert.Equal([5070], standardCriteria.ExtraCategories);
        Assert.Null(standardCriteria.AbsoluteEpisode);
    }
}
