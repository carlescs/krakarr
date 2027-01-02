using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Previewing and organizing several series through the API. The renames themselves are covered by SeriesOrganizerTests.</summary>
public abstract class SeriesOrganizeTests(KrakarrFactory factory)
{
    private const string Url = "/api/v1/series/bulk/organize";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Previews_and_queues_a_selection_as_a_background_task()
    {
        var id = await AddSeriesAsync();
        var client = await factory.AdminClientAsync(Ct);

        using var previewed = await client.PostAsJsonAsync($"{Url}/preview", new { ids = new[] { id, 999_999 } }, Ct);
        var preview = await previewed.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal((1, 1), (preview.GetProperty("checked").GetInt32(), preview.GetProperty("files").GetInt32()));
        var item = Assert.Single(preview.GetProperty("items").EnumerateArray());
        Assert.Equal("Dark", item.GetProperty("title").GetString());
        Assert.Equal("dark.mkv", Assert.Single(item.GetProperty("files").EnumerateArray()).GetProperty("existing").GetString());

        using var started = await client.PostAsJsonAsync(Url, new { ids = new[] { id }, renameFolder = true }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.Equal("Organize: 1 series", (await started.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("name").GetString());
        var tasks = await client.GetFromJsonAsync<JsonElement>("/api/v1/system/background-tasks", Ct);
        Assert.Single(tasks.EnumerateArray(), t => t.GetProperty("kind").GetString() == "organize");
    }

    [Fact]
    public async Task Rejects_an_empty_selection_and_unknown_series()
    {
        var client = await factory.AdminClientAsync(Ct);
        using var empty = await client.PostAsJsonAsync(Url, new { ids = Array.Empty<int>() }, Ct);
        using var emptyPreview = await client.PostAsJsonAsync($"{Url}/preview", new { ids = Array.Empty<int>() }, Ct);
        using var unknown = await client.PostAsJsonAsync(Url, new { ids = new[] { 999_999 } }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.NotFound), (empty.StatusCode, emptyPreview.StatusCode, unknown.StatusCode));
    }

    private async Task<int> AddSeriesAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var series = new Core.Domain.Series { TmdbId = 70523, Title = "Dark", Year = 2017, Path = "/tv/dark", QualityProfileId = await db.QualityProfiles.Select(p => p.Id).FirstAsync(Ct) };
        db.Series.Add(series);
        await db.SaveChangesAsync(Ct);
        var file = new EpisodeFile { SeriesId = series.Id, SeasonNumber = 1, RelativePath = "dark.mkv", QualityId = Qualities.WebDl1080.Id };
        db.EpisodeFiles.Add(file);
        await db.SaveChangesAsync(Ct);
        db.Episodes.Add(new Episode { SeriesId = series.Id, SeasonNumber = 1, EpisodeNumber = 1, Title = "Secrets", EpisodeFileId = file.Id });
        await db.SaveChangesAsync(Ct);
        return series.Id;
    }
}

public sealed class SeriesOrganizeSqliteTests(KrakarrFactory factory) : SeriesOrganizeTests(factory), IClassFixture<KrakarrFactory>;

public sealed class SeriesOrganizePostgresTests : SeriesOrganizeTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public SeriesOrganizePostgresTests(Postgres.PostgresKrakarrFactory factory) : base(factory) => factory.SkipIfUnavailable();
}
