using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Watched;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public abstract class WatchedMovieTests(KrakarrFactory factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static int _nextTmdb = 70_000;
    /// <summary>Password of the users these tests create; generated so no credential is written in the source.</summary>
    private static readonly string UserPassword = Guid.NewGuid().ToString("N");

    private async Task<HttpClient> UserAsync(string username, string role = "User")
    {
        var admin = await factory.AdminClientAsync(Ct);
        var res = await admin.PostAsJsonAsync("/api/v1/users", new { username, password = UserPassword, role }, Ct);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var client = factory.CreateClient(new() { HandleCookies = true });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/login", new { username, password = UserPassword }, Ct)).StatusCode);
        return client;
    }

    private async Task<int> UserIdAsync(string username)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Users.Where(u => u.Username == username).Select(u => u.Id).SingleAsync(Ct);
    }

    private async Task ConfigureAsync(bool enabled = true, bool requireApproval = true, int remindAfterDays = 7)
    {
        var admin = await factory.AdminClientAsync(Ct);
        var res = await admin.PutAsJsonAsync("/api/v1/settings/watched", new { enabled, requireApproval, remindAfterDays }, Ct);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    /// <summary>A downloaded movie (imported a day ago), requested by <paramref name="requesterId"/> when given.</summary>
    private async Task<int> SeedMovieAsync(string title, int? requesterId, bool withFile = true)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var profile = await db.QualityProfiles.MinAsync(p => p.Id, Ct);
        var tmdb = Interlocked.Increment(ref _nextTmdb);
        var movie = new Movie { TmdbId = tmdb, Title = title, Year = 2024, Path = "/nonexistent/watched/" + title, QualityProfileId = profile };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(Ct);
        if (withFile)
        {
            var file = new MovieFile { MovieId = movie.Id, RelativePath = title + ".mkv", Size = 10, QualityId = Qualities.Bluray1080.Id, DateAdded = DateTimeOffset.UtcNow.AddDays(-1) };
            db.MovieFiles.Add(file);
            await db.SaveChangesAsync(Ct);
            movie.MovieFileId = file.Id;
        }

        if (requesterId is { } userId)
        {
            db.MediaRequests.Add(new MediaRequest
            {
                Kind = RequestKind.Add, MediaType = MediaType.Movie, TmdbId = tmdb, Title = title, Year = 2024, MovieId = movie.Id,
                Status = RequestStatus.Approved, RequestedById = userId, ProcessedAt = DateTimeOffset.UtcNow,
            });
        }

        await db.SaveChangesAsync(Ct);
        return movie.Id;
    }

    private async Task<int> RecordAsync(params WatchedPlay[] plays)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<WatchedMovieDetector>().RecordAsync(plays, Ct);
    }

    private static async Task<JsonElement[]> ListAsync(HttpClient client)
    {
        var page = await client.GetFromJsonAsync<JsonElement>("/api/v1/watched", Ct);
        return page.GetProperty("results").EnumerateArray().ToArray();
    }

    private static JsonElement? Find(JsonElement[] rows, int movieId) =>
        rows.Where(r => r.GetProperty("movieId").GetInt32() == movieId).Cast<JsonElement?>().FirstOrDefault();

    private static async Task<JsonElement?> BellAsync(HttpClient client, string id)
    {
        var all = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/notifications", Ct);
        return all!.Where(n => n.GetProperty("id").GetString() == id).Cast<JsonElement?>().FirstOrDefault();
    }

    private static async Task<int> WatchedIdAsync(HttpClient client, int movieId) =>
        Find(await ListAsync(client), movieId)!.Value.GetProperty("id").GetInt32();

    private static async Task<HttpResponseMessage> AnswerAsync(HttpClient client, int watchedId, string action) =>
        await client.PostAsync($"/api/v1/watched/{watchedId}/{action}", null, Ct);

    [Fact]
    public async Task Tells_every_user_whether_the_feature_is_on()
    {
        await ConfigureAsync(enabled: false);
        var user = await UserAsync("watcher-enabled");
        Assert.False((await user.GetFromJsonAsync<JsonElement>("/api/v1/watched/enabled", Ct)).GetProperty("enabled").GetBoolean());
        await ConfigureAsync();
        Assert.True((await user.GetFromJsonAsync<JsonElement>("/api/v1/watched/enabled", Ct)).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Counts_a_requested_movie_once_its_requester_watched_it_and_others_once_the_default_account_did()
    {
        await ConfigureAsync();
        await UserAsync("watcher-a");
        var requester = await UserIdAsync("watcher-a");
        var requested = await SeedMovieAsync("Requested Seen", requester);
        var seenBySomeoneElse = await SeedMovieAsync("Requested Seen By Default", requester);
        var unrequested = await SeedMovieAsync("Unrequested Seen", null);
        var oldPlay = await SeedMovieAsync("Seen Before Import", null);
        var noFile = await SeedMovieAsync("No File", null, withFile: false);
        var now = DateTimeOffset.UtcNow;

        var added = await RecordAsync(
            new WatchedPlay(requester, requested, now),
            new WatchedPlay(null, seenBySomeoneElse, now),
            new WatchedPlay(null, unrequested, now),
            new WatchedPlay(null, oldPlay, now.AddDays(-30)),
            new WatchedPlay(null, noFile, now));
        Assert.Equal(2, added);
        // Already recorded: not added twice.
        Assert.Equal(0, await RecordAsync(new WatchedPlay(requester, requested, now)));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var rows = await db.WatchedMovies.AsNoTracking().ToDictionaryAsync(w => w.MovieId, Ct);
        Assert.Equal(requester, rows[requested].RequestedById);
        Assert.Null(rows[unrequested].RequestedById);
        Assert.False(rows.ContainsKey(seenBySomeoneElse));
        Assert.False(rows.ContainsKey(oldPlay));
        Assert.False(rows.ContainsKey(noFile));
    }

    [Fact]
    public async Task Requester_and_staff_are_asked_and_a_users_delete_waits_for_approval()
    {
        await ConfigureAsync(requireApproval: true);
        var user = await UserAsync("watcher-b");
        var bystander = await UserAsync("watcher-c");
        var admin = await factory.AdminClientAsync(Ct);
        var movieId = await SeedMovieAsync("Approval Movie", await UserIdAsync("watcher-b"));
        await RecordAsync(new WatchedPlay(await UserIdAsync("watcher-b"), movieId, DateTimeOffset.UtcNow));

        Assert.NotNull(await BellAsync(user, "watched.pending"));
        Assert.NotNull(await BellAsync(admin, "watched.pending"));
        Assert.Null(await BellAsync(bystander, "watched.pending"));
        Assert.Null(Find(await ListAsync(bystander), movieId));

        var id = await WatchedIdAsync(user, movieId);
        Assert.Equal(HttpStatusCode.NotFound, (await AnswerAsync(bystander, id, "delete")).StatusCode);

        var res = await AnswerAsync(user, id, "delete");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("AwaitingApproval", (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("outcome").GetString());
        var row = Find(await ListAsync(admin), movieId)!.Value;
        Assert.Equal("AwaitingApproval", row.GetProperty("status").GetString());
        Assert.Equal("watcher-b", row.GetProperty("deletionRequestedBy").GetString());
        Assert.NotNull(await BellAsync(admin, "watched.approval"));
        Assert.Null(await BellAsync(user, "watched.approval"));
        // Waiting for staff: "remind me later" no longer applies.
        Assert.Equal(HttpStatusCode.Conflict, (await AnswerAsync(user, id, "remind")).StatusCode);

        res = await AnswerAsync(admin, id, "delete");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("Deleted", (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("outcome").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/movies/{movieId}", Ct)).StatusCode);
        Assert.Null(Find(await ListAsync(admin), movieId));
    }

    [Fact]
    public async Task Without_approval_a_users_delete_removes_the_movie()
    {
        await ConfigureAsync(requireApproval: false);
        var user = await UserAsync("watcher-d");
        var movieId = await SeedMovieAsync("Direct Delete Movie", await UserIdAsync("watcher-d"));
        await RecordAsync(new WatchedPlay(await UserIdAsync("watcher-d"), movieId, DateTimeOffset.UtcNow));

        var res = await AnswerAsync(user, await WatchedIdAsync(user, movieId), "delete");
        Assert.Equal("Deleted", (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("outcome").GetString());
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Movies.AnyAsync(m => m.Id == movieId, Ct));
        await ConfigureAsync();
    }

    [Fact]
    public async Task Remind_hides_it_for_the_configured_days_and_keep_for_good()
    {
        await ConfigureAsync(remindAfterDays: 3);
        var user = await UserAsync("watcher-e");
        var userId = await UserIdAsync("watcher-e");
        var snoozed = await SeedMovieAsync("Snoozed Movie", userId);
        var kept = await SeedMovieAsync("Kept Movie", userId);
        await RecordAsync(new WatchedPlay(userId, snoozed, DateTimeOffset.UtcNow), new WatchedPlay(userId, kept, DateTimeOffset.UtcNow));
        Assert.Equal(2, (await BellAsync(user, "watched.pending"))!.Value.GetProperty("count").GetInt32());

        var res = await AnswerAsync(user, await WatchedIdAsync(user, snoozed), "remind");
        var remindAt = (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("remindAt").GetDateTimeOffset();
        Assert.InRange(remindAt - DateTimeOffset.UtcNow, TimeSpan.FromDays(3) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(3));
        Assert.True(Find(await ListAsync(user), snoozed)!.Value.GetProperty("snoozed").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(user, await WatchedIdAsync(user, kept), "keep")).StatusCode);
        Assert.Null(Find(await ListAsync(user), kept));
        Assert.Null(await BellAsync(user, "watched.pending"));

        // Once the reminder is due, it is back in the bell.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var row = await db.WatchedMovies.SingleAsync(w => w.MovieId == snoozed, Ct);
            row.RemindAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(1, (await BellAsync(user, "watched.pending"))!.Value.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Settings_are_validated_and_turning_off_empties_the_bell()
    {
        var admin = await factory.AdminClientAsync(Ct);
        var res = await admin.PutAsJsonAsync("/api/v1/settings/watched", new { enabled = true, requireApproval = true, remindAfterDays = 0 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);

        await ConfigureAsync();
        var movieId = await SeedMovieAsync("Off Switch Movie", null);
        await RecordAsync(new WatchedPlay(null, movieId, DateTimeOffset.UtcNow));
        Assert.NotNull(await BellAsync(admin, "watched.pending"));
        await ConfigureAsync(enabled: false);
        Assert.Null(await BellAsync(admin, "watched.pending"));
        await ConfigureAsync();
    }

    [Fact]
    public void Plain_users_may_answer()
    {
        Assert.Equal(UserRole.User, Krakarr.Host.Auth.RoleAccess.RequiredRole("POST", "/api/v1/watched/1/delete"));
        Assert.Equal(UserRole.User, Krakarr.Host.Auth.RoleAccess.RequiredRole("GET", "/api/v1/watched"));
        Assert.Equal(UserRole.Admin, Krakarr.Host.Auth.RoleAccess.RequiredRole("PUT", "/api/v1/settings/watched"));
        Assert.Equal(7, new WatchedMovieSettings().RemindAfterDays);
    }
}

public sealed class WatchedMovieSqliteTests(KrakarrFactory factory) : WatchedMovieTests(factory), IClassFixture<KrakarrFactory>;

public sealed class WatchedMoviePostgresTests : WatchedMovieTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public WatchedMoviePostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
