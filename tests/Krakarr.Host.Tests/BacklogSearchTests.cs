using System.Net;
using System.Net.Http.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Backlog;
using Krakarr.Indexers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public abstract class BacklogSearchTests(KrakarrFactory factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset LongAgo = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Finds nothing and records what was asked: "Movie", "Show S1" (a season) or "Show S1E2".</summary>
    private sealed class RecordingSearch : IIndexerSearchService
    {
        public List<string> Searches { get; } = [];
        public Action<string>? OnSearch { get; set; }

        public Task<IndexerSearchResult> SearchAsync(SearchCriteria criteria, IReadOnlyCollection<int>? indexerIds = null, CancellationToken ct = default)
        {
            var name = criteria.Query + (criteria.Season is { } s ? $" S{s}" : "") + (criteria.Episode is { } e ? $"E{e}" : "");
            Searches.Add(name);
            OnSearch?.Invoke(name);
            return Task.FromResult(new IndexerSearchResult([], [], []));
        }

        public Task<IndexerSearchRun> StartAsync(SearchCriteria criteria, IReadOnlyCollection<int>? indexerIds = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class Library(IServiceScope scope, RecordingSearch search, QualityProfile profile, int indexerId) : IDisposable
    {
        private static int _tmdb = 700_000;

        public KrakarrDbContext Db { get; } = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        public RecordingSearch Search { get; } = search;
        public IndexerBackoff Backoff { get; } = scope.ServiceProvider.GetRequiredService<IndexerBackoff>();
        public int IndexerId { get; } = indexerId;

        public BacklogSearchTask Task()
        {
            var task = scope.ServiceProvider.GetRequiredService<BacklogSearchTask>();
            task.Pause = TimeSpan.Zero;
            return task;
        }

        public System.Threading.Tasks.Task SettingsAsync(AutomationSettings settings) =>
            scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(settings, Ct);

        /// <summary>Runs the task once and returns what it searched for.</summary>
        public async Task<string[]> RunAsync(int max, bool cutoff = false)
        {
            await SettingsAsync(new AutomationSettings { BacklogSearchMaxItems = max, BacklogSearchCutoffUnmet = cutoff });
            Search.Searches.Clear();
            await Task().ExecuteAsync(Ct);
            Db.ChangeTracker.Clear();
            return [.. Search.Searches];
        }

        public async Task<Movie> MovieAsync(string title, DateTimeOffset? searched = null, bool low = false, DateOnly? cinemas = null)
        {
            var movie = new Movie
            {
                TmdbId = ++_tmdb, Title = title, SortTitle = title, Path = "/m/" + title, QualityProfileId = profile.Id, LastSearched = searched,
                InCinemas = cinemas, Status = cinemas is null ? MovieStatus.Released : MovieStatus.Announced,
            };
            Db.Movies.Add(movie);
            await Db.SaveChangesAsync(Ct);
            if (!low) return movie;
            var file = new MovieFile { MovieId = movie.Id, RelativePath = "f.mkv", QualityId = Qualities.WebDl720.Id, CustomFormatIds = [] };
            Db.MovieFiles.Add(file);
            await Db.SaveChangesAsync(Ct);
            movie.MovieFileId = file.Id;
            await Db.SaveChangesAsync(Ct);
            return movie;
        }

        public async Task<Core.Domain.Series> SeriesAsync(string title, params (int Season, int Number, int Age, DateTimeOffset? Searched)[] episodes)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var series = new Core.Domain.Series
            {
                TmdbId = ++_tmdb, Title = title, SortTitle = title, Path = "/s/" + title, QualityProfileId = profile.Id,
                Episodes = episodes.Select(e => new Episode { SeasonNumber = e.Season, EpisodeNumber = e.Number, AirDate = today.AddDays(-e.Age), LastSearched = e.Searched }).ToList(),
            };
            Db.Series.Add(series);
            await Db.SaveChangesAsync(Ct);
            return series;
        }

        public void Dispose()
        {
            Backoff.Reset(IndexerId);
            scope.Dispose();
        }
    }

    private async Task<Library> SetUpAsync()
    {
        var search = new RecordingSearch();
        var app = factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddScoped<IIndexerSearchService>(_ => search)));
        var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Downloads.ExecuteDeleteAsync(Ct);
        await db.Movies.ExecuteDeleteAsync(Ct);
        await db.Series.ExecuteDeleteAsync(Ct);
        await db.Indexers.ExecuteDeleteAsync(Ct);
        await db.QualityProfiles.Where(p => p.Name == "Backlog").ExecuteDeleteAsync(Ct);
        var profile = new QualityProfile { Name = "Backlog", AllowedQualityIds = [Qualities.WebDl720.Id, Qualities.Bluray1080.Id], CutoffQualityId = Qualities.Bluray1080.Id };
        var indexer = new Indexer { Name = "Backlog", BaseUrl = "https://indexer.invalid" };
        db.AddRange(profile, indexer);
        await db.SaveChangesAsync(Ct);
        return new Library(scope, search, profile, indexer.Id);
    }

    [Fact]
    public async Task Takes_a_batch_of_those_searched_longest_ago()
    {
        using var library = await SetUpAsync();
        await library.MovieAsync("Recent", LongAgo.AddDays(9));
        await library.MovieAsync("Old", LongAgo.AddDays(1));
        await library.MovieAsync("Never");
        await library.SeriesAsync("Show", (1, 1, 30, LongAgo), (2, 1, 5, LongAgo.AddDays(5)));

        // Never searched first, then the oldest, movies and episodes alike.
        Assert.Equal(["Never", "Show S1E1", "Old"], await library.RunAsync(3));
        // Those had their turn: the next run goes on with the rest before starting over.
        Assert.Equal(["Show S2E1", "Recent", "Never"], await library.RunAsync(3));
    }

    [Fact]
    public async Task Movies_and_episodes_never_searched_take_turns()
    {
        using var library = await SetUpAsync();
        foreach (var title in new[] { "A", "B", "C" }) await library.MovieAsync(title);
        await library.SeriesAsync("Show", (1, 1, 30, null));
        Assert.Equal(["A", "Show S1E1"], await library.RunAsync(2));
    }

    [Fact]
    public async Task Leaves_out_what_is_not_out_yet_or_already_downloading()
    {
        using var library = await SetUpAsync();
        await library.MovieAsync("Not out", cinemas: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30));
        var downloading = await library.MovieAsync("Downloading");
        await library.MovieAsync("Wanted", LongAgo);
        var show = await library.SeriesAsync("Show", (1, 1, 30, null), (2, 1, 9, LongAgo.AddDays(1)), (2, 2, -3, null), (0, 1, 30, null));
        library.Db.Downloads.AddRange(
            new Download { InfoHash = "backlog-1", Name = "d", SavePath = "/dl", MovieId = downloading.Id },
            new Download { InfoHash = "backlog-2", Name = "d", SavePath = "/dl", SeriesId = show.Id, EpisodeIds = [show.Episodes.Single(e => e.SeasonNumber == 1).Id] });
        await library.Db.SaveChangesAsync(Ct);

        // They don't use up the batch either.
        Assert.Equal(["Wanted", "Show S2E1"], await library.RunAsync(2));
    }

    [Fact]
    public async Task Searches_a_season_first_when_several_of_its_episodes_are_missing()
    {
        using var library = await SetUpAsync();
        var show = await library.SeriesAsync("Show", (1, 1, 30, null), (1, 2, 23, null), (2, 1, 9, null));
        Assert.Equal(["Show S1", "Show S1E1", "Show S1E2", "Show S2E1"], await library.RunAsync(10));
        Assert.True(await library.Db.Episodes.Where(e => e.SeriesId == show.Id).AllAsync(e => e.LastSearched != null, Ct));
    }

    [Fact]
    public async Task Files_below_the_cutoff_come_last_and_keep_a_share_of_the_batch()
    {
        using var library = await SetUpAsync();
        for (var i = 1; i <= 5; i++) await library.MovieAsync($"Missing {i}");
        await library.MovieAsync("Low 1", low: true);
        await library.MovieAsync("Low 2", low: true);

        Assert.Equal(["Missing 1", "Missing 2", "Missing 3", "Low 1"], await library.RunAsync(4, cutoff: true));
        // With fewer missing, upgrades use what is left; turned off, they are never searched.
        Assert.Equal(["Missing 4", "Missing 5", "Missing 1", "Missing 2", "Missing 3", "Low 2", "Low 1"], await library.RunAsync(20, cutoff: true));
        Assert.Equal(5, (await library.RunAsync(20)).Length);
    }

    [Fact]
    public async Task Stops_without_marking_anything_when_every_indexer_backs_off()
    {
        using var library = await SetUpAsync();
        await library.MovieAsync("First");
        await library.MovieAsync("Second");
        library.Search.OnSearch = _ => library.Backoff.RecordFailure(library.IndexerId, "Backlog", "down");

        Assert.Equal(["First"], await library.RunAsync(5));
        Assert.Empty(await library.RunAsync(5));
        Assert.Null((await library.Db.Movies.SingleAsync(m => m.Title == "Second", Ct)).LastSearched);
    }

    [Fact]
    public async Task A_title_whose_search_fails_does_not_hold_up_the_others()
    {
        using var library = await SetUpAsync();
        await library.MovieAsync("Broken");
        await library.SeriesAsync("Bad show", (1, 1, 30, null));
        await library.MovieAsync("Fine");
        library.Search.OnSearch = name =>
        {
            if (name != "Fine") throw new InvalidOperationException("boom");
        };

        Assert.Equal(["Broken", "Bad show S1E1"], await library.RunAsync(2));
        Assert.Equal(["Fine"], await library.RunAsync(1));
    }

    [Fact]
    public async Task Is_off_by_default_and_a_restart_keeps_the_schedule()
    {
        using var library = await SetUpAsync();
        await library.SettingsAsync(new AutomationSettings());
        Assert.Null(await library.Task().GetIntervalAsync(Ct));

        await library.RunAsync(1);
        await library.SettingsAsync(new AutomationSettings { BacklogSearchEnabled = true, BacklogSearchIntervalHours = 6 });
        Assert.Equal(TimeSpan.FromHours(6), await library.Task().GetIntervalAsync(Ct));
        Assert.InRange(await library.Task().GetInitialDelayAsync(Ct), TimeSpan.FromHours(5.9), TimeSpan.FromHours(6));

        var client = await factory.AdminClientAsync(Ct);
        foreach (var bad in new object[] { new { backlogSearchIntervalHours = 0 }, new { backlogSearchMaxItems = 0 }, new { backlogSearchMaxItems = 1000 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/v1/settings/automation", bad, Ct)).StatusCode);
    }
}

public sealed class BacklogSearchSqliteTests(KrakarrFactory factory) : BacklogSearchTests(factory), IClassFixture<KrakarrFactory>;

public sealed class BacklogSearchPostgresTests : BacklogSearchTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public BacklogSearchPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
