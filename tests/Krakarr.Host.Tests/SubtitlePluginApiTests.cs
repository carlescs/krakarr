using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Subtitles;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Adding a subtitle provider as a DLL, using it and unloading it over the API.</summary>
public sealed class SubtitlePluginApiTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    [Fact]
    public async Task The_providers_Krakarr_comes_with_are_plugins_too()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);

        var plugins = (await client.GetFromJsonAsync<JsonElement>("/api/v1/plugins/subtitles", ct)).GetProperty("plugins").EnumerateArray()
            .Where(p => p.GetProperty("bundled").GetBoolean()).ToList();
        Assert.Equal(6, plugins.Count);
        Assert.All(plugins, p => Assert.Equal("Loaded", p.GetProperty("state").GetString()));

        var providers = (await client.GetFromJsonAsync<JsonElement>("/api/v1/subtitles/providers", ct)).EnumerateArray()
            .Where(p => p.GetProperty("plugin").ValueKind == JsonValueKind.Null).Select(p => p.GetProperty("name").GetString());
        Assert.Equal(["gestdown", "opensubtitles", "subdivx", "subdl", "subtitulamos", "yifysubtitles"], providers);

        (await client.PostAsync("/api/v1/plugins/subtitles/Krakarr.Subtitles.Gestdown/unload", null, ct)).EnsureSuccessStatusCode();
        Assert.DoesNotContain("\"gestdown\"", await client.GetStringAsync("/api/v1/subtitles/providers", ct));
        (await client.PostAsync("/api/v1/plugins/subtitles/Krakarr.Subtitles.Gestdown/load", null, ct)).EnsureSuccessStatusCode();
        Assert.Contains("\"gestdown\"", await client.GetStringAsync("/api/v1/subtitles/providers", ct));
    }

    [Fact]
    public async Task A_dll_in_the_plugins_folder_becomes_a_provider_until_it_is_unloaded()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        var folder = Path.Combine(factory.Services.GetRequiredService<KrakarrPaths>().PluginsDirectory, "subtitles");
        Assert.True(Directory.Exists(folder));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Krakarr.Subtitles.SamplePlugin.dll"), Path.Combine(folder, "sample.dll"), overwrite: true);

        var list = await PostAsync("scan");
        Assert.Equal(folder, list.GetProperty("directory").GetString());
        Assert.Equal("Loaded", State(list));
        var provider = Assert.Single(await ProvidersAsync(), p => p.GetProperty("name").GetString() == "sample");
        Assert.Equal("sample", provider.GetProperty("plugin").GetString());

        // Its settings are stored like any provider's, and its key is masked.
        var settings = new SubtitleSettings { Providers = { ["sample"] = new SubtitleProviderSettings { Enabled = true, ApiKey = "secret" } } };
        (await client.PutAsJsonAsync("/api/v1/settings/subtitles", settings, ct)).EnsureSuccessStatusCode();
        Assert.DoesNotContain("secret", await client.GetStringAsync("/api/v1/settings/subtitles", ct));
        Assert.Contains(await ProvidersAsync(), p => p.GetProperty("name").GetString() == "sample" && p.GetProperty("configured").GetBoolean());

        // A search that is already going asks for the providers again, so it stops using the plugin too.
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<SubtitleService>();
        Assert.Contains(service.Providers, p => p.Name == "sample");

        Assert.Equal("Unloaded", State(await PostAsync("sample/unload")));
        Assert.DoesNotContain(await ProvidersAsync(), p => p.GetProperty("name").GetString() == "sample");
        Assert.DoesNotContain(service.Providers, p => p.Name == "sample");
        Assert.Equal("Loaded", State(await PostAsync("sample/load")));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/plugins/subtitles/nope/unload", null, ct)).StatusCode);

        string? State(JsonElement l) => Assert.Single(l.GetProperty("plugins").EnumerateArray(), p => p.GetProperty("id").GetString() == "sample").GetProperty("state").GetString();
        async Task<List<JsonElement>> ProvidersAsync() => (await client.GetFromJsonAsync<JsonElement>("/api/v1/subtitles/providers", ct)).EnumerateArray().ToList();
        async Task<JsonElement> PostAsync(string path)
        {
            var response = await client.PostAsync("/api/v1/plugins/subtitles/" + path, null, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
    }

    [Fact]
    public async Task Settings_a_plugin_declares_are_stored_checked_and_guard_its_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        var folder = Path.Combine(factory.Services.GetRequiredService<KrakarrPaths>().PluginsDirectory, "subtitles");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Krakarr.Subtitles.SamplePlugin.dll"), Path.Combine(folder, "sample.dll"), overwrite: true);
        await PostAsync("/api/v1/plugins/subtitles/scan");

        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync("key", "not an address")).StatusCode);
        (await SaveAsync("key", "https://one.example")).EnsureSuccessStatusCode();
        var stored = await client.GetStringAsync("/api/v1/settings/subtitles", ct);
        Assert.Contains("https://one.example", stored);
        Assert.DoesNotContain("\"key\"", stored);

        // The stored key is only used for the address it was saved with, in tests too.
        Assert.Contains("works with https://one.example", await TestAsync("https://one.example/"));
        Assert.Contains("Enter the API key again", await TestAsync("https://two.example"));
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(Secrets.Mask, "https://two.example")).StatusCode);
        (await SaveAsync(Secrets.Mask, "https://one.example")).EnsureSuccessStatusCode();

        // While it is unloaded nobody knows what its settings mean: they are hidden, and survive a save.
        await PostAsync("/api/v1/plugins/subtitles/sample/unload");
        Assert.DoesNotContain("one.example", await client.GetStringAsync("/api/v1/settings/subtitles", ct));
        (await SaveAsync(Secrets.Mask, "https://two.example")).EnsureSuccessStatusCode();
        await PostAsync("/api/v1/plugins/subtitles/sample/load");
        Assert.Contains("works with https://one.example", await TestAsync("https://one.example"));

        static object Settings(string key, string server) =>
            new { providers = new Dictionary<string, object> { ["sample"] = new { enabled = true, apiKey = key, values = new { server } } } };
        Task<HttpResponseMessage> SaveAsync(string key, string server) => client.PutAsJsonAsync("/api/v1/settings/subtitles", Settings(key, server), ct);
        async Task<string> TestAsync(string server) =>
            await (await client.PostAsJsonAsync("/api/v1/subtitles/providers/test?provider=sample", Settings(Secrets.Mask, server), ct)).Content.ReadAsStringAsync(ct);
        async Task PostAsync(string path) => (await client.PostAsync(path, null, ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Plugins_are_listed_by_kind_for_admins_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        var kinds = await client.GetFromJsonAsync<JsonElement>("/api/v1/plugins", ct);
        Assert.Equal(["downloads", "indexers", "mediaservers", "notifications", "ratings", "scenemapping", "series", "subtitles"], kinds.EnumerateArray().Select(k => k.GetProperty("kind").GetString()).Order());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/plugins/nope", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/plugins/nope/scan", null, ct)).StatusCode);
        Assert.Equal(Krakarr.Core.Domain.UserRole.Admin, Krakarr.Host.Auth.RoleAccess.RequiredRole("GET", "/api/v1/plugins/subtitles"));
    }
}
