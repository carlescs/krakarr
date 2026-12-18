using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public abstract class DashboardLayoutTests(KrakarrFactory factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> LoginAsync(string username = "admin", string password = "correct-horse")
    {
        var client = factory.CreateClient(new() { HandleCookies = true });
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", Ct);
        var url = status.GetProperty("setupRequired").GetBoolean() ? "/api/v1/auth/setup" : "/api/v1/auth/login";
        var res = await client.PostAsJsonAsync(url, new { username, password, setupToken = KrakarrFactory.TestSetupToken }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        return client;
    }

    [Fact]
    public async Task Keeps_a_dashboard_layout_per_user()
    {
        var admin = await LoginAsync();
        var secret = Guid.NewGuid().ToString("N"); // throwaway accounts: no fixed password in the source
        foreach (var (name, role) in new[] { ("layout-a", "Manager"), ("layout-b", "Manager"), ("layout-c", "User") })
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/v1/users", new { username = name, password = secret, role }, Ct)).StatusCode);
        var a = await LoginAsync("layout-a", secret);
        var b = await LoginAsync("layout-b", secret);

        // Nothing saved: the default layout.
        Assert.Equal(0, (await a.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/layout", Ct)).GetProperty("panels").GetArrayLength());

        var layout = new { panels = new object[] { new { id = "library", size = "Large", hidden = false }, new { id = "users", size = "Small", hidden = true } } };
        Assert.Equal(HttpStatusCode.OK, (await a.PutAsJsonAsync("/api/v1/dashboard/layout", layout, Ct)).StatusCode);

        var saved = (await a.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/layout", Ct)).GetProperty("panels");
        Assert.Equal(["library", "users"], saved.EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToArray());
        Assert.Equal("Large", saved[0].GetProperty("size").GetString());
        Assert.True(saved[1].GetProperty("hidden").GetBoolean());

        // Another user still has the default.
        Assert.Equal(0, (await b.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/layout", Ct)).GetProperty("panels").GetArrayLength());

        // Reset.
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/v1/dashboard/layout", Ct)).StatusCode);
        Assert.Equal(0, (await a.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/layout", Ct)).GetProperty("panels").GetArrayLength());

        // The dashboard is for staff only.
        var c = await LoginAsync("layout-c", secret);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/v1/dashboard/layout", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("/api/v1/dashboard/layout", layout, Ct)).StatusCode);
    }

    [Theory]
    [InlineData("""{"panels":[{"id":"Library","size":"Large","hidden":false}]}""")]
    [InlineData("""{"panels":[{"id":"","size":"Large","hidden":false}]}""")]
    [InlineData("""{"panels":[{"id":"a","size":"Small","hidden":false},{"id":"a","size":"Large","hidden":false}]}""")]
    [InlineData("""{"panels":[{"id":"a","size":"Huge","hidden":false}]}""")]
    [InlineData("""{"panels":null}""")]
    [InlineData("""{"columns":6,"panels":[{"id":"a","x":0,"y":0,"w":2,"hidden":false}]}""")]
    [InlineData("""{"panels":[{"id":"a","x":0,"y":0,"w":2,"h":1,"hidden":false}]}""")] // places need the grid they are on
    [InlineData("""{"columns":3,"panels":[{"id":"a","x":0,"y":0,"w":1,"h":1,"hidden":false}]}""")]
    [InlineData("""{"columns":6,"panels":[{"id":"a","x":0,"y":0,"w":5,"h":1,"hidden":false}]}""")]
    [InlineData("""{"columns":6,"panels":[{"id":"a","x":0,"y":0,"w":1,"h":1,"hidden":false}]}""")]
    [InlineData("""{"columns":6,"panels":[{"id":"a","x":0,"y":0,"w":2,"h":0,"hidden":false}]}""")]
    [InlineData("""{"columns":6,"panels":[{"id":"a","x":1,"y":0,"w":2,"h":1,"hidden":false}]}""")]
    [InlineData("""{"columns":6,"panels":[{"id":"a","x":4,"y":0,"w":3,"h":1,"hidden":false}]}""")]
    [InlineData("""{"columns":6,"panels":[{"id":"a","x":-1,"y":0,"w":2,"h":1,"hidden":false}]}""")]
    [InlineData("""{"columns":6,"panels":[{"id":"a","x":0,"y":5000,"w":2,"h":1,"hidden":false}]}""")]
    public async Task Rejects_invalid_dashboard_layouts(string body)
    {
        var admin = await LoginAsync();
        var res = await admin.PutAsync("/api/v1/dashboard/layout", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Still_reads_layouts_saved_with_widths_only()
    {
        var admin = await LoginAsync();
        // As saved by the first version of the layout, before panels had a place and a height.
        var old = new { panels = new object[] { new { id = "downloads", size = "Medium", hidden = false }, new { id = "users", size = "Small", hidden = true } } };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/v1/dashboard/layout", old, Ct)).StatusCode);

        var saved = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/layout", Ct)).GetProperty("panels");
        Assert.Equal("Medium", saved[0].GetProperty("size").GetString());
        Assert.True(saved[1].GetProperty("hidden").GetBoolean());
        Assert.Equal(JsonValueKind.Null, saved[0].GetProperty("x").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/v1/dashboard/layout", Ct)).StatusCode);
    }

    [Fact]
    public async Task Keeps_panels_in_thirds_and_halves()
    {
        var admin = await LoginAsync();
        var layout = new
        {
            columns = 6,
            panels = new object[]
            {
                new { id = "library", x = 0, y = 0, w = 3, h = 2, hidden = false },
                new { id = "requests", x = 3, y = 0, w = 3, h = 2, hidden = false },
                new { id = "users", x = 4, y = 2, w = 2, h = 1, hidden = true },
                // A half then a third, and a third then a half.
                new { id = "activity", x = 0, y = 3, w = 3, h = 1, hidden = false },
                new { id = "recent", x = 3, y = 3, w = 2, h = 1, hidden = false },
                new { id = "upcoming", x = 0, y = 4, w = 2, h = 1, hidden = false },
                new { id = "downloads", x = 2, y = 4, w = 3, h = 1, hidden = false },
            },
        };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/v1/dashboard/layout", layout, Ct)).StatusCode);

        var saved = await admin.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/layout", Ct);
        Assert.Equal(6, saved.GetProperty("columns").GetInt32());
        var requests = saved.GetProperty("panels")[1];
        Assert.Equal((3, 3), (requests.GetProperty("x").GetInt32(), requests.GetProperty("w").GetInt32()));
        Assert.True(saved.GetProperty("panels")[2].GetProperty("hidden").GetBoolean());
        Assert.Equal([0, 3, 0, 2], saved.GetProperty("panels").EnumerateArray().Skip(3).Select(p => p.GetProperty("x").GetInt32()).ToArray());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/v1/dashboard/layout", Ct)).StatusCode);
    }

    [Fact]
    public async Task Still_reads_layouts_saved_on_the_three_column_grid()
    {
        var admin = await LoginAsync();
        // As stored by the first free grid: a bare list of panels, places in three columns, no "columns".
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            await db.Users.Where(u => u.Username == "admin").ExecuteUpdateAsync(s => s.SetProperty(u => u.DashboardLayout,
                """[{"id":"library","hidden":false,"x":1,"y":0,"w":2,"h":3}]"""), Ct);
        }

        var saved = await admin.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/layout", Ct);
        Assert.False(saved.TryGetProperty("columns", out var columns) && columns.ValueKind != JsonValueKind.Null);
        var library = saved.GetProperty("panels")[0];
        Assert.Equal(("library", 1, 2), (library.GetProperty("id").GetString(), library.GetProperty("x").GetInt32(), library.GetProperty("w").GetInt32()));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/v1/dashboard/layout", Ct)).StatusCode);
    }

    [Fact]
    public async Task Rejects_more_panels_than_a_dashboard_can_have()
    {
        var admin = await LoginAsync();
        var panels = Enumerable.Range(0, Endpoints.DashboardEndpoints.MaxLayoutPanels + 1).Select(i => new { id = $"p{i}", x = 0, y = i, w = 2, h = 1, hidden = false });
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/v1/dashboard/layout", new { columns = 6, panels }, Ct)).StatusCode);
    }
}

public sealed class DashboardLayoutSqliteTests(KrakarrFactory factory) : DashboardLayoutTests(factory), IClassFixture<KrakarrFactory>;

public sealed class DashboardLayoutPostgresTests : DashboardLayoutTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public DashboardLayoutPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
