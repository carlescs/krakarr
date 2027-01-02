using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Notifications.Discord;
using Krakarr.Notifications.Gotify;
using Krakarr.Notifications.Ntfy;
using Krakarr.Notifications.Telegram;
using Krakarr.Notifications.Webhook;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Notifications.Tests;

public sealed class NotificationRequestsTests
{
    private const string Discord = "https://discord.com/api/webhooks/1/secret";
    private const string Poster = "https://image.tmdb.org/t/p/w500/dune.jpg";

    private static readonly NotificationMessage Imported = new(NotificationEvents.Imported, "Dune", 2021, Quality: "Bluray-1080p",
        Release: "Dune.2021.1080p.BluRay_x264-GRP", Indexer: "Tracker", PosterUrl: Poster, MovieId: 7);

    private static readonly NotificationMessage Failed = new(NotificationEvents.Failed, "Tom & <Jerry>", 1940, Episodes: "S01E02",
        Release: "Tom.S01E02", Details: "Stalled", SeriesId: 3);

    private static readonly IHttpClientFactory Http = new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
    private static readonly WebhookNotifications Webhook = new(Http);
    private static readonly DiscordNotifications DiscordService = new(Http);
    private static readonly TelegramNotifications Telegram = new(Http);
    private static readonly NtfyNotifications Ntfy = new(Http);
    private static readonly GotifyNotifications Gotify = new(Http);

    private static async Task<(HttpRequestMessage Request, JsonElement Body)> BuildAsync(HttpNotificationService service, PluginValues settings,
        NotificationMessage message)
    {
        settings = PluginFields.Restore(service.Descriptor.Fields, settings, null)!;
        Assert.Null(NotificationSender.Problem(service, settings));
        var request = service.Build(settings, message);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
        return (request, JsonDocument.Parse(await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement);
    }

    [Fact]
    public async Task Webhooks_get_every_field_as_json()
    {
        var (request, body) = await BuildAsync(Webhook, Values.Of(("url", " https://example.com/hook?a=1 "), ("token", "Basic abc")), Imported);

        Assert.Equal("https://example.com/hook?a=1", request.RequestUri!.ToString());
        Assert.Equal("Basic abc", request.Headers.GetValues("Authorization").Single());
        Assert.Equal("Imported", body.GetProperty("event").GetString());
        Assert.Equal("Movie", body.GetProperty("mediaType").GetString());
        Assert.Equal("Dune", body.GetProperty("title").GetString());
        Assert.Equal(2021, body.GetProperty("year").GetInt32());
        Assert.Equal("Bluray-1080p", body.GetProperty("quality").GetString());
        Assert.Equal("Dune.2021.1080p.BluRay_x264-GRP", body.GetProperty("release").GetString());
        Assert.Equal(Poster, body.GetProperty("posterUrl").GetString());
        Assert.Equal(7, body.GetProperty("movieId").GetInt32());

        var (plain, failed) = await BuildAsync(Webhook, Values.Of(("url", "https://example.com/hook")), Failed);
        Assert.False(plain.Headers.Contains("Authorization"));
        Assert.Equal("Failed", failed.GetProperty("event").GetString());
        Assert.Equal("Series", failed.GetProperty("mediaType").GetString());
        Assert.Equal("S01E02", failed.GetProperty("episodes").GetString());
        Assert.Equal("Stalled", failed.GetProperty("details").GetString());

        var (_, test) = await BuildAsync(Webhook, Values.Of(("url", "https://example.com/hook")), NotificationMessage.Sample());
        Assert.Equal("Test", test.GetProperty("event").GetString());
    }

    [Fact]
    public async Task Discord_gets_an_embed_with_the_poster()
    {
        var (request, body) = await BuildAsync(DiscordService, Values.Of(("token", Discord)), Imported);

        Assert.Equal(Discord, request.RequestUri!.ToString());
        Assert.Empty(body.GetProperty("allowed_mentions").GetProperty("parse").EnumerateArray());
        var embed = body.GetProperty("embeds")[0];
        Assert.Equal("Imported: Dune (2021)", embed.GetProperty("title").GetString());
        Assert.Equal(Poster, embed.GetProperty("thumbnail").GetProperty("url").GetString());
        var fields = embed.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!, f => f.GetProperty("value").GetString());
        Assert.Equal("Bluray-1080p", fields["Quality"]);
        Assert.Equal(@"Dune.2021.1080p.BluRay\_x264-GRP", fields["Release"]);

        var (_, failed) = await BuildAsync(DiscordService, Values.Of(("token", Discord)), Failed with { Details = new string('x', 3000) });
        var failure = failed.GetProperty("embeds")[0];
        Assert.False(failure.TryGetProperty("thumbnail", out _));
        Assert.NotEqual(embed.GetProperty("color").GetInt32(), failure.GetProperty("color").GetInt32());
        Assert.Equal(1024, failure.GetProperty("fields")[0].GetProperty("value").GetString()!.Length);

        var (_, grabbed) = await BuildAsync(DiscordService, Values.Of(("token", Discord)), Imported with { Event = NotificationEvents.Grabbed });
        Assert.NotEqual(embed.GetProperty("color").GetInt32(), grabbed.GetProperty("embeds")[0].GetProperty("color").GetInt32());
    }

    [Fact]
    public async Task Telegram_gets_escaped_html_and_the_poster_as_preview()
    {
        var bot = $"123:{Guid.NewGuid():N}-d_e";
        var settings = Values.Of(("token", bot), ("chatId", "-100123"));
        var (request, body) = await BuildAsync(Telegram, settings, Failed);

        Assert.Equal($"https://api.telegram.org/bot{bot}/sendMessage", request.RequestUri!.ToString());
        Assert.Equal("-100123", body.GetProperty("chat_id").GetString());
        Assert.Equal("HTML", body.GetProperty("parse_mode").GetString());
        Assert.Equal("<b>Download failed: Tom &amp; &lt;Jerry&gt; S01E02</b>\nReason: Stalled\nRelease: Tom.S01E02", body.GetProperty("text").GetString());
        Assert.True(body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());

        var (_, imported) = await BuildAsync(Telegram, settings, Imported);
        Assert.Equal(Poster, imported.GetProperty("link_preview_options").GetProperty("url").GetString());
    }

    [Fact]
    public async Task Ntfy_publishes_to_the_topic_on_the_public_server_by_default()
    {
        var (request, body) = await BuildAsync(Ntfy, Values.Of(("topic", "krakarr")), Imported);
        Assert.Equal("https://ntfy.sh/", request.RequestUri!.ToString());
        Assert.False(request.Headers.Contains("Authorization"));
        Assert.Equal("krakarr", body.GetProperty("topic").GetString());
        Assert.Equal("Imported: Dune (2021)", body.GetProperty("title").GetString());
        Assert.Equal(Poster, body.GetProperty("icon").GetString());
        Assert.Equal(3, body.GetProperty("priority").GetInt32());

        var (own, failed) = await BuildAsync(Ntfy, Values.Of(("url", "https://ntfy.example.com/"), ("topic", "krakarr"), ("token", "tk_1")), Failed);
        Assert.Equal("https://ntfy.example.com/", own.RequestUri!.ToString());
        Assert.Equal("Bearer tk_1", own.Headers.GetValues("Authorization").Single());
        Assert.Equal(4, failed.GetProperty("priority").GetInt32());
    }

    [Fact]
    public async Task Gotify_gets_the_token_in_a_header()
    {
        var settings = Values.Of(("url", "https://example.com/gotify/"), ("token", "app"));
        var (request, body) = await BuildAsync(Gotify, settings, Imported);
        Assert.Equal("https://example.com/gotify/message", request.RequestUri!.ToString());
        Assert.Equal("app", request.Headers.GetValues("X-Gotify-Key").Single());
        Assert.Equal(Poster, body.GetProperty("extras").GetProperty("client::notification").GetProperty("bigImageUrl").GetString());

        var (_, failed) = await BuildAsync(Gotify, settings, Failed);
        Assert.Equal(8, failed.GetProperty("priority").GetInt32());
        Assert.False(failed.TryGetProperty("extras", out _));
    }

    [Theory]
    [InlineData("webhook", null, null, null, null)]
    [InlineData("webhook", "ftp://example.com", null, null, null)]
    [InlineData("webhook", "https://example.com", "a\nX-Other: b", null, null)]
    [InlineData("discord", null, null, null, null)]
    [InlineData("discord", null, "https://evil.example/api/webhooks/1/x", null, null)]
    [InlineData("discord", null, "https://notdiscord.com/api/webhooks/1/x", null, null)]
    [InlineData("telegram", null, "not a token", "1", null)]
    [InlineData("telegram", null, "1:a/../b", "1", null)]
    [InlineData("telegram", null, "1:abc", null, null)]
    [InlineData("ntfy", null, null, null, null)]
    [InlineData("ntfy", "nowhere", null, null, "topic")]
    [InlineData("ntfy", null, null, null, "a/b")]
    [InlineData("gotify", "https://example.com", null, null, null)]
    [InlineData("gotify", null, "app", null, null)]
        public void Unusable_settings_are_refused(string name, string? url, string? token, string? chatId, string? topic)
    {
        var service = new INotificationService[] { Webhook, DiscordService, Telegram, Ntfy, Gotify }.Single(s => s.Name == name);
        var settings = PluginFields.Restore(service.Descriptor.Fields, Values.Of(("url", url), ("token", token), ("chatId", chatId), ("topic", topic)), null) ?? [];
        Assert.NotNull(NotificationSender.Problem(service, settings));
    }
}

internal static class Values
{
    /// <summary>Settings as entered: a null is one that was left empty.</summary>
    public static PluginValues Of(params (string Key, string? Value)[] values) => new(values.Select(v => KeyValuePair.Create(v.Key, JsonSerializer.SerializeToElement(v.Value))));
}
