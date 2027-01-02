using Krakarr.MediaServers.Plex;

namespace Krakarr.MediaServers.Tests;

public sealed class MediaServerMatchingTests
{
    private static MediaServerItem Item(string id, string name, int? year, params (string Key, string Value)[] ids) =>
        new(id, name, year, ids.ToDictionary(i => i.Key, i => (string?)i.Value));

    [Fact]
    public void Prefers_a_provider_id_match_over_the_name()
    {
        var lookup = new MediaServerLookup(MediaServerTitleKind.Movie, "Dune", null, 2021, 438631, null, "tt1160419");
        var items = new[] { Item("old", "Dune", 1984, ("Tmdb", "841")), Item("new", "Dune: Part One", 2021, ("Tmdb", "438631")) };
        Assert.Equal("new", MediaServerMatching.Match(items, lookup)?.Id);
    }

    [Fact]
    public void Matches_ids_case_insensitively_and_by_imdb_or_tvdb()
    {
        var series = new MediaServerLookup(MediaServerTitleKind.Series, "Breaking Bad", null, 2008, null, 81189, null);
        Assert.Equal("a", MediaServerMatching.Match([Item("a", "Something else", 2008, ("tvdb", "81189"))], series)?.Id);
        var movie = new MediaServerLookup(MediaServerTitleKind.Movie, "Alien", null, 1979, 348, null, "tt0078748");
        Assert.Equal("b", MediaServerMatching.Match([Item("b", "Alien", 1979, ("IMDB", "TT0078748"))], movie)?.Id);
    }

    [Fact]
    public void Falls_back_to_name_and_year_but_not_onto_a_different_title()
    {
        var lookup = new MediaServerLookup(MediaServerTitleKind.Movie, "Spider-Man: No Way Home", null, 2021, 634649, null, null);
        Assert.Equal("x", MediaServerMatching.Match([Item("x", "Spider-Man No Way Home", 2022)], lookup)?.Id);
        Assert.Null(MediaServerMatching.Match([Item("y", "Spider-Man: No Way Home", 2021, ("Tmdb", "1"))], lookup));
        Assert.Null(MediaServerMatching.Match([Item("z", "Spider-Man: No Way Home", 2010)], lookup));
    }

    [Fact]
    public void Matches_episodes_by_id_then_by_number_including_multi_episode_files()
    {
        static MediaServerItem Ep(string id, int season, int number, int? end = null, params (string Key, string Value)[] ids) =>
            new(id, "Ep", null, ids.ToDictionary(i => i.Key, i => (string?)i.Value), season, number, end);
        var items = new[] { Ep("e1", 1, 1), Ep("e2", 1, 2, 3), Ep("e5", 1, 5, null, ("Tvdb", "555")) };

        Assert.Equal("e5", MediaServerMatching.MatchEpisode(items, new(1, 4, null, 555))?.Id);
        Assert.Equal("e1", MediaServerMatching.MatchEpisode(items, new(1, 1, null, 999))?.Id);
        Assert.Equal("e2", MediaServerMatching.MatchEpisode(items, new(1, 3, null, null))?.Id);
        Assert.Null(MediaServerMatching.MatchEpisode(items, new(1, 4, null, null)));
        Assert.Null(MediaServerMatching.MatchEpisode(items, new(2, 1, null, null)));
    }

    [Fact]
    public void Matches_a_whole_series_of_episodes_at_once()
    {
        static MediaServerItem Ep(string id, int season, int number, int? end = null, params (string Key, string Value)[] ids) =>
            new(id, "Ep", null, ids.ToDictionary(i => i.Key, i => (string?)i.Value), season, number, end);
        var items = new[] { Ep("e1", 1, 1), Ep("e2", 1, 2, 3), Ep("e5", 1, 5, null, ("Tvdb", "555")), Ep("s2e1", 2, 1) };

        var matches = MediaServerMatching.MatchEpisodes(items, [new(1, 4, null, 555), new(1, 1, null, 999), new(1, 3, null, null), new(1, 4, null, null), new(2, 1, null, null), new(3, 1, null, null)]);
        Assert.Equal(["e5", "e1", "e2", null, "s2e1", null], matches.Select(m => m?.Id));
    }

    [Fact]
    public void Reports_progress_only_while_part_way_watched()
    {
        static double? Progress(bool played, long position, long? duration) => MediaServerPlay.From(played, 0, position, duration, null).Progress;
        Assert.Equal(0.25, Progress(false, 250, 1000));
        Assert.Null(Progress(true, 250, 1000));
        Assert.Null(Progress(false, 250, null));
        Assert.Null(Progress(false, 0, 1000));
    }

    [Fact]
    public async Task Reads_plex_items_with_guids_and_view_state()
    {
        var xml = """
            <MediaContainer size="2">
              <Video ratingKey="10" title="Pilot" parentIndex="1" index="1" duration="60000" viewCount="3" lastViewedAt="1700000000">
                <Media id="1"><Part id="1" file="/tv/a.mkv" /></Media>
                <Guid id="tvdb://555" /><Guid id="tmdb://66" />
              </Video>
              <Video ratingKey="11" title="Two" parentIndex="1" index="2" duration="60000" viewOffset="15000" />
              <Directory ratingKey="99" title="Not a video" />
            </MediaContainer>
            """;
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new() { Async = true });
        var items = await PlexMediaServer.ReadItemsAsync(reader, "Video");

        Assert.Equal(2, items.Count);
        Assert.Equal("555", items[0].ProviderIds!["tvdb"]);
        Assert.Equal("66", items[0].ProviderIds!["Tmdb"]);
        var first = items[0].Play!;
        Assert.True(first.Played);
        Assert.Equal(3, first.PlayCount);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), first.LastPlayed);
        Assert.Equal(0.25, items[1].Play!.Progress);
        Assert.Equal((1, 2), (items[1].SeasonNumber, items[1].EpisodeNumber));
    }

    [Fact]
    public async Task Reads_movie_and_episode_plays_from_the_plex_history()
    {
        var xml = """
            <MediaContainer>
              <Video historyKey="/status/sessions/history/1" type="episode" ratingKey="73" grandparentKey="/library/metadata/7" parentIndex="2" index="4" viewedAt="1700000000" />
              <Video type="movie" ratingKey="5" viewedAt="1600000000" />
              <Video type="track" ratingKey="9" viewedAt="1600000000" />
              <Video type="movie" ratingKey="6" />
            </MediaContainer>
            """;
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new() { Async = true });
        var plays = await PlexMediaServer.ReadHistoryAsync(reader, 10);
        Assert.Equal([new PlexPlay(false, "7", 2, 4, DateTimeOffset.FromUnixTimeSeconds(1700000000)), new PlexPlay(true, "5", null, null, DateTimeOffset.FromUnixTimeSeconds(1600000000))], plays);
    }
}
