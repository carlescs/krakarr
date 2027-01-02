using Krakarr.Core.Configuration;
using Krakarr.MediaServers.Plex;

namespace Krakarr.MediaServers.Tests;

public sealed class MediaServerPathTests
{
    [Theory]
    [InlineData("/data/movies/Dune (2021)", "/data/movies/Dune (2021)")]
    [InlineData("/data/tv/Show/Season 01", "/media/tv/Show/Season 01")]
    [InlineData("/data/tv", "/media/tv")]
    [InlineData("/data/tv-other/Show", "/data/tv-other/Show")] // not under /data/tv
    [InlineData("/data/anime/Show", "D:\\Anime\\Show")]
    [InlineData("/data/anime/Show/Season 01", "D:\\Anime\\Show\\Season 01")]
    [InlineData("/data/tv/kids/Bluey", "/kids/Bluey")] // the longest mapping wins
    public void Maps_krakarr_paths_to_server_paths(string path, string expected)
    {
        PathMapping[] mappings =
        [
            new() { From = "/data/tv/", To = "/media/tv" },
            new() { From = "/data/anime", To = "D:\\Anime\\" },
            new() { From = "/data/tv/kids", To = "/kids" },
            new() { From = "", To = "/ignored" },
        ];
        Assert.Equal(expected, MediaServerPaths.Map(path, mappings));
    }

    [Fact]
    public void Picks_the_plex_section_containing_the_path()
    {
        var sections = PlexMediaServer.Sections(System.Xml.Linq.XDocument.Parse("""
            <MediaContainer size="3">
              <Directory key="1" type="movie" title="Movies"><Location id="1" path="/media/movies" /></Directory>
              <Directory key="2" type="show" title="TV"><Location id="2" path="/media/tv" /><Location id="3" path="/media/tv2/" /></Directory>
              <Directory key="3" type="show" title="Kids"><Location id="4" path="/media/tv/kids" /></Directory>
            </MediaContainer>
            """));
        Assert.Equal("1", PlexMediaServer.Match(sections, "/media/movies/Dune (2021)")?.Key);
        Assert.Equal("2", PlexMediaServer.Match(sections, "/media/tv2/Show/Season 01")?.Key);
        Assert.Equal("3", PlexMediaServer.Match(sections, "/media/tv/kids/Bluey")?.Key);
        Assert.Null(PlexMediaServer.Match(sections, "/media/movies-4k/Dune"));
    }
}

public sealed class MediaServerRefreshQueueTests
{
    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-11-25T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void Groups_changes_until_the_folder_is_quiet()
    {
        var queue = new MediaServerRefreshQueue(_time);
        // A season pack: ten episodes into the same season folder, a second apart.
        for (var i = 0; i < 10; i++)
        {
            queue.PathChanged("/tv/Show/Season 01/");
            _time.Advance(TimeSpan.FromSeconds(1));
            Assert.Null(queue.TakeDue());
        }

        _time.Advance(MediaServerRefreshQueue.Quiet);
        var batch = queue.TakeDue();
        Assert.NotNull(batch);
        Assert.False(batch.Everything);
        Assert.Equal(["/tv/Show/Season 01"], batch.Folders);
        Assert.Null(queue.TakeDue());
    }

    [Fact]
    public void A_parent_folder_covers_its_subfolders()
    {
        var queue = new MediaServerRefreshQueue(_time);
        queue.PathChanged("/tv/Show/Season 01");
        queue.PathChanged("/tv/Show/Season 02");
        queue.PathChanged("/tv/Show");
        queue.PathChanged("/tv/Show/Season 03");
        queue.PathChanged("/tv/Show2");
        Assert.Equal(2, queue.PendingCount);

        _time.Advance(MediaServerRefreshQueue.Quiet);
        Assert.Equal(["/tv/Show", "/tv/Show2"], queue.TakeDue()!.Folders.Order());
    }

    [Fact]
    public void Steady_changes_still_flush_after_the_maximum_wait()
    {
        var queue = new MediaServerRefreshQueue(_time);
        var waited = TimeSpan.Zero;
        while (waited < MediaServerRefreshQueue.MaxWait)
        {
            queue.PathChanged("/movies/Busy");
            Assert.Null(queue.TakeDue());
            _time.Advance(TimeSpan.FromSeconds(5));
            waited += TimeSpan.FromSeconds(5);
        }

        Assert.Equal(["/movies/Busy"], queue.TakeDue()!.Folders);
    }

    [Fact]
    public void Too_many_folders_become_one_full_refresh()
    {
        var queue = new MediaServerRefreshQueue(_time);
        for (var i = 0; i <= MediaServerRefreshQueue.Capacity; i++) queue.PathChanged($"/movies/Movie {i}");
        Assert.Equal(0, queue.PendingCount);
        queue.PathChanged("/movies/One more");

        _time.Advance(MediaServerRefreshQueue.Quiet);
        var batch = queue.TakeDue();
        Assert.True(batch!.Everything);
        Assert.Empty(batch.Folders);
        Assert.Null(queue.TakeDue());
    }
}
