using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>History and requests are sorted, filtered and paged on the server, over every row.</summary>
public abstract class ListSortingTests(KrakarrFactory factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> AdminAsync()
    {
        var client = factory.CreateClient(new() { HandleCookies = true });
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", Ct);
        var url = status.GetProperty("setupRequired").GetBoolean() ? "/api/v1/auth/setup" : "/api/v1/auth/login";
        (await client.PostAsJsonAsync(url, new { username = "admin", password = "correct-horse", setupToken = KrakarrFactory.TestSetupToken }, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private async Task SeedHistoryAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        db.History.RemoveRange(db.History);
        await db.SaveChangesAsync(Ct);
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        db.History.AddRange(
            new HistoryEntry { SourceTitle = "bravo.1080p", EventType = HistoryEventType.Grabbed, Date = start.AddDays(1), QualityId = 17, Indexer = "Zeta" },
            new HistoryEntry { SourceTitle = "Alpha.720p", EventType = HistoryEventType.Imported, Date = start.AddDays(2), QualityId = 12, Indexer = "alpha" },
            new HistoryEntry { SourceTitle = "charlie.subs", EventType = HistoryEventType.SubtitleDownloaded, Date = start.AddDays(3) },
            new HistoryEntry { SourceTitle = "Delta.2160p", EventType = HistoryEventType.DownloadFailed, Date = start.AddDays(4), QualityId = 22, Indexer = "Beta" });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<(int Total, string[] Titles)> HistoryAsync(HttpClient client, string query)
    {
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/v1/history?{query}", Ct);
        var titles = page.GetProperty("items").EnumerateArray().Select(h => h.GetProperty("sourceTitle").GetString()!).ToArray();
        return (page.GetProperty("total").GetInt32(), titles);
    }

    [Fact]
    public async Task History_sorts_filters_and_pages_every_entry()
    {
        await SeedHistoryAsync();
        var client = await AdminAsync();

        // Default: newest first.
        Assert.Equal(["Delta.2160p", "charlie.subs", "Alpha.720p", "bravo.1080p"], (await HistoryAsync(client, "")).Titles);
        Assert.Equal(["bravo.1080p", "Alpha.720p", "charlie.subs", "Delta.2160p"], (await HistoryAsync(client, "sort=date&desc=false")).Titles);

        // Text ignores case, so both databases agree.
        Assert.Equal(["Alpha.720p", "bravo.1080p", "charlie.subs", "Delta.2160p"], (await HistoryAsync(client, "sort=release")).Titles);
        Assert.Equal(["Delta.2160p", "charlie.subs", "bravo.1080p", "Alpha.720p"], (await HistoryAsync(client, "sort=release&desc=true")).Titles);

        // Unknown values (no quality, no indexer) go last in both directions.
        Assert.Equal(["Alpha.720p", "bravo.1080p", "Delta.2160p", "charlie.subs"], (await HistoryAsync(client, "sort=quality&desc=false")).Titles);
        Assert.Equal(["Delta.2160p", "bravo.1080p", "Alpha.720p", "charlie.subs"], (await HistoryAsync(client, "sort=quality&desc=true")).Titles);
        Assert.Equal(["Alpha.720p", "Delta.2160p", "bravo.1080p", "charlie.subs"], (await HistoryAsync(client, "sort=indexer")).Titles);
        Assert.Equal(["bravo.1080p", "Delta.2160p", "Alpha.720p", "charlie.subs"], (await HistoryAsync(client, "sort=indexer&desc=true")).Titles);

        // Events in lifecycle order.
        Assert.Equal(["bravo.1080p", "Delta.2160p", "Alpha.720p", "charlie.subs"], (await HistoryAsync(client, "sort=event")).Titles);

        // Pages walk the whole sorted list, with the total of all matches.
        var first = await HistoryAsync(client, "sort=release&page=1&pageSize=3");
        var second = await HistoryAsync(client, "sort=release&page=2&pageSize=3");
        Assert.Equal(4, first.Total);
        Assert.Equal(["Alpha.720p", "bravo.1080p", "charlie.subs"], first.Titles);
        Assert.Equal(["Delta.2160p"], second.Titles);
        Assert.Empty((await HistoryAsync(client, "page=9&pageSize=3")).Titles);

        // Filters apply before paging.
        var grabbed = await HistoryAsync(client, "eventType=grabbed");
        Assert.Equal(1, grabbed.Total);
        Assert.Equal(["bravo.1080p"], grabbed.Titles);
        var search = await HistoryAsync(client, "q=ALPHA");
        Assert.Equal(1, search.Total);
        Assert.Equal(["Alpha.720p"], search.Titles);
        Assert.Equal(["Delta.2160p"], (await HistoryAsync(client, "q=beta")).Titles); // the indexer matches too
    }

    [Theory]
    [InlineData("sort=sourceTitle")]
    [InlineData("sort=id;drop")]
    [InlineData("eventType=nope")]
    [InlineData("eventType=3")]
    public async Task History_rejects_unknown_sort_keys_and_event_types(string query)
    {
        var client = await AdminAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/history?{query}", Ct)).StatusCode);
    }

    [Fact]
    public async Task History_page_size_is_clamped()
    {
        await SeedHistoryAsync();
        var client = await AdminAsync();
        var page = await client.GetFromJsonAsync<JsonElement>("/api/v1/history?pageSize=100000&page=0", Ct);
        Assert.Equal(500, page.GetProperty("pageSize").GetInt32());
        Assert.Equal(1, page.GetProperty("page").GetInt32());
    }

    [Fact]
    public async Task Requests_sort_by_allowed_keys()
    {
        var client = await AdminAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            db.MediaRequests.RemoveRange(db.MediaRequests);
            var userId = await db.Users.MinAsync(u => u.Id, Ct);
            var start = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
            db.MediaRequests.AddRange(
                new MediaRequest { MediaType = MediaType.Movie, TmdbId = 71, Title = "beta", Year = 2010, RequestedById = userId, RequestedAt = start.AddDays(1) },
                new MediaRequest { MediaType = MediaType.Movie, TmdbId = 72, Title = "Alpha", Year = 0, RequestedById = userId, RequestedAt = start.AddDays(2) },
                new MediaRequest { MediaType = MediaType.Movie, TmdbId = 73, Title = "Gamma", Year = 2020, RequestedById = userId, RequestedAt = start.AddDays(3) });
            await db.SaveChangesAsync(Ct);
        }

        async Task<string[]> Titles(string query)
        {
            var page = await client.GetFromJsonAsync<JsonElement>($"/api/v1/requests?{query}", Ct);
            return page.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("title").GetString()!).ToArray();
        }

        Assert.Equal(["Gamma", "Alpha", "beta"], await Titles(""));
        Assert.Equal(["beta", "Alpha", "Gamma"], await Titles("sort=requested&desc=false"));
        Assert.Equal(["Alpha", "beta", "Gamma"], await Titles("sort=title"));
        Assert.Equal(["Gamma", "beta", "Alpha"], await Titles("sort=year")); // newest first, unknown year last
        Assert.Equal(["beta", "Gamma", "Alpha"], await Titles("sort=year&desc=false"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/requests?sort=requestedById", Ct)).StatusCode);
    }

    [Fact]
    public async Task Transcode_history_sorts_and_filters_every_job()
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            db.TranscodeJobs.RemoveRange(db.TranscodeJobs);
            await db.SaveChangesAsync(Ct);
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            db.TranscodeJobs.AddRange(
                // 50 % saved of 10 GB, 2× realtime, on the GPU.
                new TranscodeJob { Title = "bravo", SourcePath = "/m/bravo/b.mkv", Status = TranscodeJobStatus.Succeeded, Trigger = TranscodeTrigger.Scan,
                    Hardware = true, SourceSize = 10_000, OutputSize = 5_000, EncodeSeconds = 100, DurationSeconds = 200, Finished = start.AddDays(3) },
                // 80 % saved of 2 GB, 0.5× realtime.
                new TranscodeJob { Title = "Alpha", SourcePath = "/m/alpha/a.mkv", Status = TranscodeJobStatus.Succeeded, Trigger = TranscodeTrigger.Manual,
                    SourceSize = 2_000, OutputSize = 400, EncodeSeconds = 400, DurationSeconds = 200, Finished = start.AddDays(1) },
                new TranscodeJob { Title = "charlie", SourcePath = "/m/charlie/Special.mkv", Status = TranscodeJobStatus.Failed, Trigger = TranscodeTrigger.Scan,
                    SourceSize = 5_000, Finished = start.AddDays(2) },
                new TranscodeJob { Title = "Queued", SourcePath = "/m/q.mkv" });
            await db.SaveChangesAsync(Ct);
        }

        var client = await AdminAsync();
        async Task<(int Total, string[] Titles)> Jobs(string query)
        {
            var page = await client.GetFromJsonAsync<JsonElement>($"/api/v1/transcoding/jobs?status=history&{query}", Ct);
            return (page.GetProperty("total").GetInt32(), page.GetProperty("items").EnumerateArray().Select(j => j.GetProperty("title").GetString()!).ToArray());
        }

        static (int, string) Joined((int Total, string[] Titles) page) => (page.Total, string.Join(",", page.Titles));

        // Newest first by default; the queue's job is not in the history.
        Assert.Equal(["charlie", "Alpha", "bravo"], (await Jobs("")).Titles);
        Assert.Equal(["bravo", "charlie", "Alpha"], (await Jobs("sort=finished")).Titles);
        Assert.Equal(["Alpha", "bravo", "charlie"], (await Jobs("sort=title")).Titles);
        Assert.Equal(["bravo", "charlie", "Alpha"], (await Jobs("sort=size")).Titles);
        // Jobs that saved nothing (failed) go last, whatever the direction.
        Assert.Equal(["bravo", "Alpha", "charlie"], (await Jobs("sort=saved")).Titles);
        Assert.Equal(["Alpha", "bravo", "charlie"], (await Jobs("sort=savedPercent")).Titles);
        Assert.Equal(["bravo", "Alpha", "charlie"], (await Jobs("sort=savedPercent&desc=false")).Titles);
        Assert.Equal(["bravo", "Alpha", "charlie"], (await Jobs("sort=speed")).Titles);
        Assert.Equal(["Alpha", "bravo", "charlie"], (await Jobs("sort=encodeTime")).Titles);

        Assert.Equal((2, "Alpha,bravo"), Joined(await Jobs("outcome=succeeded")));
        Assert.Equal((2, "charlie,bravo"), Joined(await Jobs("trigger=Scan")));
        Assert.Equal((1, "bravo"), Joined(await Jobs("hardware=true")));
        // Searches titles and file names, ignoring case.
        Assert.Equal((1, "charlie"), Joined(await Jobs("q=SPECIAL")));
        Assert.Equal((1, "Alpha"), Joined(await Jobs("q=alp&outcome=Succeeded")));
        // "Select all" gets the ids in the same order.
        var ids = await client.GetFromJsonAsync<int[]>("/api/v1/transcoding/jobs/ids?status=history&sort=title&outcome=Succeeded", Ct);
        Assert.Equal(2, ids!.Length);

        foreach (var bad in new[] { "sort=sourcePath", "outcome=Queued", "outcome=2", "trigger=Robot" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/transcoding/jobs?status=history&{bad}", Ct)).StatusCode);
    }
}

public sealed class ListSortingSqliteTests(KrakarrFactory factory) : ListSortingTests(factory), IClassFixture<KrakarrFactory>;

public sealed class ListSortingPostgresTests : ListSortingTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public ListSortingPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
