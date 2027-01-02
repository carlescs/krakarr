using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Krakarr.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Stands in for Gotify and friends, and for whoever else listens to history.</summary>
public sealed class NotificationAgentFakes : HttpMessageHandler, IHistoryObserver
{
    public ConcurrentQueue<(Uri Uri, string? Key)> Requests { get; } = new();
    public ConcurrentQueue<HistoryEntry> History { get; } = new();
    public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

    public void Added(HistoryEntry entry) => History.Enqueue(entry);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue((request.RequestUri!, request.Headers.TryGetValues("X-Gotify-Key", out var key) ? key.Single() : null));
        return Task.FromResult(new HttpResponseMessage(Answer));
    }
}

public sealed class NotificationAgentFactory : KrakarrFactory
{
    public NotificationAgentFakes Fakes { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IHistoryObserver>(Fakes);
            services.AddHttpClient(HttpNotificationService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Fakes);
        });
    }
}

public sealed class NotificationAgentTests(NotificationAgentFactory factory) : IClassFixture<NotificationAgentFactory>
{
    private const string Agents = "/api/v1/notification-agents";
    private static readonly string AppToken = Guid.NewGuid().ToString("N");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Gotify(string? token, string url = "https://gotify.example.com", string name = "Phone", int id = 0) =>
        new { id, name, type = "Gotify", enabled = true, events = new[] { "Imported", "Failed" }, settings = new { url, token } };

    private async Task<string?> StoredTokenAsync(int id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().NotificationAgents.AsNoTracking().SingleAsync(a => a.Id == id, Ct)).Settings.Text("token");
    }

    [Fact]
    public async Task Agents_are_created_edited_tested_and_deleted_without_showing_their_token()
    {
        var client = await factory.AdminClientAsync(Ct);
        var created = await client.PostAsJsonAsync(Agents, Gotify(AppToken), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        var list = await client.GetStringAsync(Agents, Ct);
        Assert.DoesNotContain(AppToken, list, StringComparison.Ordinal);
        var listed = JsonDocument.Parse(list).RootElement.EnumerateArray().Single(a => a.GetProperty("id").GetInt32() == id);
        Assert.Equal(Secrets.Mask, listed.GetProperty("settings").GetProperty("token").GetString());
        Assert.Equal(["Imported", "Failed"], listed.GetProperty("events").EnumerateArray().Select(e => e.GetString()));

        // The mask stands for the stored token, in the form's test as well...
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{Agents}/{id}", Gotify(Secrets.Mask, name: "Renamed"), Ct)).StatusCode);
        Assert.Equal(AppToken, await StoredTokenAsync(id));
        var test = await (await client.PostAsJsonAsync($"{Agents}/test", Gotify(Secrets.Mask, id: id), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(test.GetProperty("success").GetBoolean());
        Assert.Equal((new Uri("https://gotify.example.com/message"), AppToken), factory.Fakes.Requests.Last());

        // ...but never goes to another server or kind of service.
        var sent = factory.Fakes.Requests.Count;
        var elsewhere = Gotify(Secrets.Mask, "https://elsewhere.example.com", id: id);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{Agents}/{id}", elsewhere, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{Agents}/test", elsewhere, Ct)).StatusCode);
        var webhook = new { id, name = "Hook", type = "Webhook", enabled = true, events = Array.Empty<string>(), settings = new { url = "https://gotify.example.com", token = Secrets.Mask } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{Agents}/{id}", webhook, Ct)).StatusCode);
        Assert.Equal(sent, factory.Fakes.Requests.Count);

        factory.Fakes.Answer = HttpStatusCode.Unauthorized;
        var failed = await (await client.PostAsJsonAsync($"{Agents}/test", Gotify("wrong"), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        factory.Fakes.Answer = HttpStatusCode.OK;
        Assert.False(failed.GetProperty("success").GetBoolean());
        Assert.Contains("HTTP 401", failed.GetProperty("message").GetString(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Agents}/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{Agents}/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{Agents}/{id}", Gotify("x"), Ct)).StatusCode);
    }

    [Fact]
    public async Task Incomplete_agents_are_refused()
    {
        var client = await factory.AdminClientAsync(Ct);
        foreach (var bad in new[] { Gotify("t", name: " "), Gotify("t", name: new string('n', 101)), Gotify(null), Gotify("t", url: "nowhere"), Gotify(Secrets.Mask) })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Agents, bad, Ct)).StatusCode);
    }

    [Fact]
    public async Task Services_come_from_plugins_and_an_agent_outlives_its_own()
    {
        var client = await factory.AdminClientAsync(Ct);
        var services = await client.GetFromJsonAsync<JsonElement>($"{Agents}/services", Ct);
        Assert.Equal(["Discord", "Gotify", "ntfy", "Telegram", "Webhook"], services.EnumerateArray().Select(s => s.GetProperty("displayName").GetString()));
        var ntfy = services[2];
        Assert.Equal(["url", "topic", "token"], ntfy.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("key").GetString()));

        // The token is pasted with a line break; the server is the public one unless told otherwise, so naming it changes nothing.
        var created = await client.PostAsJsonAsync(Agents, Ntfy(null, AppToken + "\n"), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var agent = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = agent.GetProperty("id").GetInt32();
        Assert.Equal(("ntfy", "https://ntfy.sh"), (agent.GetProperty("type").GetString(), agent.GetProperty("settings").GetProperty("url").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{Agents}/{id}", Ntfy("https://ntfy.sh/", Secrets.Mask), Ct)).StatusCode);
        Assert.Equal(AppToken, await StoredTokenAsync(id));

        (await client.PostAsync("/api/v1/plugins/notifications/Krakarr.Notifications.Ntfy/unload", null, Ct)).EnsureSuccessStatusCode();
        var listed = (await client.GetFromJsonAsync<JsonElement>(Agents, Ct)).EnumerateArray().Single(a => a.GetProperty("id").GetInt32() == id);
        Assert.All(listed.GetProperty("settings").EnumerateObject(), v => Assert.Equal(Secrets.Mask, v.Value.GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{Agents}/test", Ntfy(null, "t", id: id), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Agents, Ntfy(null, "t"), Ct)).StatusCode);

        // It can still be renamed, which leaves its settings alone.
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{Agents}/{id}", Ntfy("https://elsewhere.example.com", "other", "Renamed"), Ct)).StatusCode);
        Assert.Equal(AppToken, await StoredTokenAsync(id));
        (await client.PostAsync("/api/v1/plugins/notifications/Krakarr.Notifications.Ntfy/load", null, Ct)).EnsureSuccessStatusCode();
        listed = (await client.GetFromJsonAsync<JsonElement>(Agents, Ct)).EnumerateArray().Single(a => a.GetProperty("id").GetInt32() == id);
        Assert.Equal(("Renamed", "krakarr"), (listed.GetProperty("name").GetString(), listed.GetProperty("settings").GetProperty("topic").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Agents}/{id}", Ct)).StatusCode);

        static object Ntfy(string? url, string token, string name = "Topic", int id = 0) =>
            new { id, name, type = "NTFY", enabled = true, events = Array.Empty<string>(), settings = new { url, token, topic = "krakarr" } };
    }

    [Fact]
    public async Task Observers_hear_about_announced_history_only()
    {
        var hub = factory.Services.GetRequiredService<IEventHub>();
        var entry = new HistoryEntry { EventType = HistoryEventType.Grabbed, SourceTitle = "Dune", Notice = new(Episodes: "S01E01") };
        await hub.PublishAsync(EventNames.HistoryAdded, entry, Ct);
        await hub.PublishAsync(EventNames.MovieUpdated, new { Id = 1 }, Ct);
        Assert.Same(entry, Assert.Single(factory.Fakes.History));
        Assert.DoesNotContain("notice", JsonSerializer.Serialize(entry, JsonSerializerOptions.Web), StringComparison.OrdinalIgnoreCase);
    }
}
