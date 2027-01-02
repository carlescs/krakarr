using System.Text.Json;
using Krakarr.Core.Domain;

namespace Krakarr.Notifications.Tests;

public sealed class NotificationRequestsTests
{
    private const string Discord = "https://discord.com/api/webhooks/1/secret";
    private const string Poster = "https://image.tmdb.org/t/p/w500/dune.jpg";

    private static readonly NotificationMessage Imported = new(NotificationEvents.Imported, "Dune", 2021, Quality: "Bluray-1080p",
        Release: "Dune.2021.1080p.BluRay_x264-GRP", Indexer: "Tracker", PosterUrl: Poster, MovieId: 7);

    private static readonly NotificationMessage Failed = new(NotificationEvents.Failed, "Tom & <Jerry>", 1940, Episodes: "S01E02",
        Release: "Tom.S01E02", Details: "Stalled", SeriesId: 3);

    private static async Task<(HttpRequestMessage Request, JsonElement Body)> BuildAsync(NotificationAgentType type, NotificationAgentSettings settings,
        NotificationMessage message)
    {
        settings = NotificationRequests.Normalize(type, settings);
        Assert.Null(NotificationRequests.Problem(type, settings));
        var request = NotificationRequests.Build(type, settings, message);
        Assert.Equal(HttpMethod.Post, request.Method);
        return (request, JsonDocument.Parse(await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement);
    }

    [Fact]
    public async Task Webhooks_get_every_field_as_json()
    {
        var (request, body) = await BuildAsync(NotificationAgentType.Webhook, new() { Url = " https://example.com/hook?a=1 ", Token = "Basic abc" }, Imported);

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

        var (plain, failed) = await BuildAsync(NotificationAgentType.Webhook, new() { Url = "https://example.com/hook" }, Failed);
        Assert.False(plain.Headers.Contains("Authorization"));
        Assert.Equal("Failed", failed.GetProperty("event").GetString());
        Assert.Equal("Series", failed.GetProperty("mediaType").GetString());
        Assert.Equal("S01E02", failed.GetProperty("episodes").GetString());
        Assert.Equal("Stalled", failed.GetProperty("details").GetString());

        var (_, test) = await BuildAsync(NotificationAgentType.Webhook, new() { Url = "https://example.com/hook" }, NotificationMessage.Sample());
        Assert.Equal("Test", test.GetProperty("event").GetString());
    }

    [Fact]
    public async Task Discord_gets_an_embed_with_the_poster()
    {
        var (request, body) = await BuildAsync(NotificationAgentType.Discord, new() { Token = Discord }, Imported);

        Assert.Equal(Discord, request.RequestUri!.ToString());
        Assert.Empty(body.GetProperty("allowed_mentions").GetProperty("parse").EnumerateArray());
        var embed = body.GetProperty("embeds")[0];
        Assert.Equal("Imported: Dune (2021)", embed.GetProperty("title").GetString());
        Assert.Equal(Poster, embed.GetProperty("thumbnail").GetProperty("url").GetString());
        var fields = embed.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!, f => f.GetProperty("value").GetString());
        Assert.Equal("Bluray-1080p", fields["Quality"]);
        Assert.Equal(@"Dune.2021.1080p.BluRay\_x264-GRP", fields["Release"]);

        var (_, failed) = await BuildAsync(NotificationAgentType.Discord, new() { Token = Discord }, Failed with { Details = new string('x', 3000) });
        var failure = failed.GetProperty("embeds")[0];
        Assert.False(failure.TryGetProperty("thumbnail", out _));
        Assert.NotEqual(embed.GetProperty("color").GetInt32(), failure.GetProperty("color").GetInt32());
        Assert.Equal(1024, failure.GetProperty("fields")[0].GetProperty("value").GetString()!.Length);

        var (_, grabbed) = await BuildAsync(NotificationAgentType.Discord, new() { Token = Discord }, Imported with { Event = NotificationEvents.Grabbed });
        Assert.NotEqual(embed.GetProperty("color").GetInt32(), grabbed.GetProperty("embeds")[0].GetProperty("color").GetInt32());
    }

    [Fact]
    public async Task Telegram_gets_escaped_html_and_the_poster_as_preview()
    {
        var bot = $"123:{Guid.NewGuid():N}-d_e";
        var settings = new NotificationAgentSettings { Token = bot, ChatId = "-100123" };
        var (request, body) = await BuildAsync(NotificationAgentType.Telegram, settings, Failed);

        Assert.Equal($"https://api.telegram.org/bot{bot}/sendMessage", request.RequestUri!.ToString());
        Assert.Equal("-100123", body.GetProperty("chat_id").GetString());
        Assert.Equal("HTML", body.GetProperty("parse_mode").GetString());
        Assert.Equal("<b>Download failed: Tom &amp; &lt;Jerry&gt; S01E02</b>\nReason: Stalled\nRelease: Tom.S01E02", body.GetProperty("text").GetString());
        Assert.True(body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());

        var (_, imported) = await BuildAsync(NotificationAgentType.Telegram, settings, Imported);
        Assert.Equal(Poster, imported.GetProperty("link_preview_options").GetProperty("url").GetString());
    }

    [Fact]
    public async Task Ntfy_publishes_to_the_topic_on_the_public_server_by_default()
    {
        var (request, body) = await BuildAsync(NotificationAgentType.Ntfy, new() { Topic = "krakarr" }, Imported);
        Assert.Equal("https://ntfy.sh/", request.RequestUri!.ToString());
        Assert.False(request.Headers.Contains("Authorization"));
        Assert.Equal("krakarr", body.GetProperty("topic").GetString());
        Assert.Equal("Imported: Dune (2021)", body.GetProperty("title").GetString());
        Assert.Equal(Poster, body.GetProperty("icon").GetString());
        Assert.Equal(3, body.GetProperty("priority").GetInt32());

        var (own, failed) = await BuildAsync(NotificationAgentType.Ntfy, new() { Url = "https://ntfy.example.com/", Topic = "krakarr", Token = "tk_1" }, Failed);
        Assert.Equal("https://ntfy.example.com/", own.RequestUri!.ToString());
        Assert.Equal("Bearer tk_1", own.Headers.GetValues("Authorization").Single());
        Assert.Equal(4, failed.GetProperty("priority").GetInt32());
    }

    [Fact]
    public async Task Gotify_gets_the_token_in_a_header()
    {
        var settings = new NotificationAgentSettings { Url = "https://example.com/gotify/", Token = "app" };
        var (request, body) = await BuildAsync(NotificationAgentType.Gotify, settings, Imported);
        Assert.Equal("https://example.com/gotify/message", request.RequestUri!.ToString());
        Assert.Equal("app", request.Headers.GetValues("X-Gotify-Key").Single());
        Assert.Equal(Poster, body.GetProperty("extras").GetProperty("client::notification").GetProperty("bigImageUrl").GetString());

        var (_, failed) = await BuildAsync(NotificationAgentType.Gotify, settings, Failed);
        Assert.Equal(8, failed.GetProperty("priority").GetInt32());
        Assert.False(failed.TryGetProperty("extras", out _));
    }

    [Theory]
    [InlineData(NotificationAgentType.Webhook, null, null, null, null)]
    [InlineData(NotificationAgentType.Webhook, "ftp://example.com", null, null, null)]
    [InlineData(NotificationAgentType.Webhook, "https://example.com", "a\nX-Other: b", null, null)]
    [InlineData(NotificationAgentType.Discord, null, null, null, null)]
    [InlineData(NotificationAgentType.Discord, null, "https://evil.example/api/webhooks/1/x", null, null)]
    [InlineData(NotificationAgentType.Discord, null, "https://notdiscord.com/api/webhooks/1/x", null, null)]
    [InlineData(NotificationAgentType.Telegram, null, "not a token", "1", null)]
    [InlineData(NotificationAgentType.Telegram, null, "1:a/../b", "1", null)]
    [InlineData(NotificationAgentType.Telegram, null, "1:abc", null, null)]
    [InlineData(NotificationAgentType.Ntfy, null, null, null, null)]
    [InlineData(NotificationAgentType.Ntfy, "nowhere", null, null, "topic")]
    [InlineData(NotificationAgentType.Ntfy, null, null, null, "a/b")]
    [InlineData(NotificationAgentType.Gotify, "https://example.com", null, null, null)]
    [InlineData(NotificationAgentType.Gotify, null, "app", null, null)]
    [InlineData((NotificationAgentType)99, null, null, null, null)]
    public void Unusable_settings_are_refused(NotificationAgentType type, string? url, string? token, string? chatId, string? topic)
    {
        var settings = NotificationRequests.Normalize(type, new() { Url = url, Token = token, ChatId = chatId, Topic = topic });
        Assert.NotNull(NotificationRequests.Problem(type, settings));
    }
}
