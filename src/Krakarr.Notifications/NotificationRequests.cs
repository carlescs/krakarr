using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Krakarr.Core.Domain;

namespace Krakarr.Notifications;

/// <summary>Turns a <see cref="NotificationMessage"/> into the request each service expects, and checks an agent's settings.</summary>
public static partial class NotificationRequests
{
    public const string DefaultNtfyUrl = "https://ntfy.sh";

    private const int Green = 0x22C55E;
    private const int Blue = 0x3B82F6;
    private const int Red = 0xEF4444;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions WebhookJson = new(JsonSerializerDefaults.Web);

    private static readonly string[] DiscordHosts = ["discord.com", "discordapp.com"];

    [GeneratedRegex("^[0-9]+:[A-Za-z0-9_-]+$", RegexOptions.None, 1000)]
    private static partial Regex TelegramToken();

    [GeneratedRegex("^(-?[0-9]+|@[A-Za-z0-9_]+)$", RegexOptions.None, 1000)]
    private static partial Regex TelegramChat();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.None, 1000)]
    private static partial Regex NtfyTopic();

    /// <summary>Why an agent can't send with these settings, or null. The settings are trimmed (<see cref="Normalize"/>).</summary>
    public static string? Problem(NotificationAgentType type, NotificationAgentSettings s) => type switch
    {
        NotificationAgentType.Webhook => !IsHttp(s.Url) ? "Enter the webhook's address, starting with http:// or https://" : HeaderProblem(s.Token),
        NotificationAgentType.Discord => IsDiscordWebhook(s.Token) ? null : "Enter a Discord webhook URL (https://discord.com/api/webhooks/…)",
        NotificationAgentType.Telegram => TelegramProblem(s),
        NotificationAgentType.Ntfy => NtfyProblem(s),
        NotificationAgentType.Gotify => GotifyProblem(s),
        _ => "Unknown type of notification",
    };

    private static string? TelegramProblem(NotificationAgentSettings s)
    {
        if (s.Token is null || !TelegramToken().IsMatch(s.Token)) return "Enter the bot token BotFather gave you, like 123456:ABC-DEF";
        return s.ChatId is not null && TelegramChat().IsMatch(s.ChatId) ? null : "Enter the chat id (a number), or a channel's @name";
    }

    private static string? NtfyProblem(NotificationAgentSettings s)
    {
        if (!IsHttp(s.Url)) return "Enter the ntfy server's address, starting with http:// or https://";
        if (s.Topic is null || !NtfyTopic().IsMatch(s.Topic)) return "Enter the ntfy topic: letters, digits, - and _";
        return HeaderProblem(s.Token);
    }

    private static string? GotifyProblem(NotificationAgentSettings s)
    {
        if (!IsHttp(s.Url)) return "Enter the Gotify server's address, starting with http:// or https://";
        return s.Token is null ? "Enter the Gotify application token" : HeaderProblem(s.Token);
    }

    /// <summary>Header values are printable ASCII; a line break could add headers.</summary>
    private static string? HeaderProblem(string? value) =>
        value is null || value.All(c => c is >= ' ' and <= '~') ? null : "The token has characters that can't be sent";

    /// <summary>The settings <paramref name="type"/> uses, trimmed; blanks become null and what belongs to other types is dropped.</summary>
    public static NotificationAgentSettings Normalize(NotificationAgentType type, NotificationAgentSettings? s)
    {
        var url = type switch
        {
            NotificationAgentType.Ntfy => Clean(s?.Url) ?? DefaultNtfyUrl,
            NotificationAgentType.Webhook or NotificationAgentType.Gotify => Clean(s?.Url),
            _ => null,
        };
        return new()
        {
            Url = url,
            Token = Clean(s?.Token),
            ChatId = type == NotificationAgentType.Telegram ? Clean(s?.ChatId) : null,
            Topic = type == NotificationAgentType.Ntfy ? Clean(s?.Topic) : null,
        };
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsHttp(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsDiscordWebhook(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && DiscordHosts.Any(h => uri.Host == h || uri.Host.EndsWith("." + h, StringComparison.Ordinal))
        && uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal);

    /// <summary>The request that delivers <paramref name="message"/>; the settings must have passed <see cref="Problem"/>.</summary>
    public static HttpRequestMessage Build(NotificationAgentType type, NotificationAgentSettings settings, NotificationMessage message) => type switch
    {
        NotificationAgentType.Webhook => Webhook(settings, message),
        NotificationAgentType.Discord => Post(settings.Token!, Discord(message)),
        NotificationAgentType.Telegram => Post($"https://api.telegram.org/bot{settings.Token}/sendMessage", Telegram(settings, message)),
        NotificationAgentType.Ntfy => Ntfy(settings, message),
        NotificationAgentType.Gotify => Gotify(settings, message),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private static HttpRequestMessage Post(string url, object body, JsonSerializerOptions? options = null) =>
        new(HttpMethod.Post, url) { Content = JsonContent.Create(body, body.GetType(), options: options ?? Json) };

    private static HttpRequestMessage Webhook(NotificationAgentSettings settings, NotificationMessage m)
    {
        var request = Post(settings.Url!, new
        {
            Event = m.Test ? "Test" : m.Event.ToString(),
            MediaType = MediaTypeOf(m),
            m.Title,
            m.Year,
            m.Episodes,
            m.Quality,
            m.Release,
            m.Indexer,
            m.Details,
            m.PosterUrl,
            m.MovieId,
            m.SeriesId,
            m.Date,
        }, WebhookJson);
        if (settings.Token is not null) request.Headers.TryAddWithoutValidation("Authorization", settings.Token);
        return request;
    }

    private static string? MediaTypeOf(NotificationMessage m)
    {
        if (m.MovieId is not null) return nameof(MediaType.Movie);
        return m.SeriesId is not null ? nameof(MediaType.Series) : null;
    }

    /// <summary>An embed: https://discord.com/developers/docs/resources/webhook#execute-webhook (limits: title 256, field 1024).</summary>
    private static object Discord(NotificationMessage m) => new
    {
        Username = "Krakarr",
        AllowedMentions = new { Parse = Array.Empty<string>() },
        Embeds = new[]
        {
            new
            {
                Title = Truncate(EscapeMarkdown(m.Heading), 256),
                Color = Color(m),
                Fields = m.Facts().Select(f => new { f.Name, Value = Truncate(EscapeMarkdown(f.Value), 1024), Inline = f.Name is "Quality" or "Indexer" }),
                Thumbnail = m.PosterUrl is null ? null : new { Url = m.PosterUrl },
                Timestamp = m.Date,
            },
        },
    };

    private static int Color(NotificationMessage m)
    {
        if (m.Failed) return Red;
        return m.Event == NotificationEvents.Grabbed ? Blue : Green;
    }

    /// <summary>
    /// A text message (4096 characters at most) that shows the poster as its link preview. Unlike a photo message, it still
    /// arrives when Telegram can't load the picture.
    /// </summary>
    private static object Telegram(NotificationAgentSettings settings, NotificationMessage m) => new
    {
        settings.ChatId,
        ParseMode = "HTML",
        Text = $"<b>{EscapeHtml(Truncate(m.Heading, 500))}</b>\n{EscapeHtml(Truncate(m.Text, 2000))}",
        LinkPreviewOptions = m.PosterUrl is null ? (object)new { IsDisabled = true } : new { Url = m.PosterUrl, PreferSmallMedia = true },
    };

    /// <summary>Published as JSON to the server's root, as the topic's own URL only takes ASCII titles: https://docs.ntfy.sh/publish/#publish-as-json</summary>
    private static HttpRequestMessage Ntfy(NotificationAgentSettings settings, NotificationMessage m)
    {
        var request = Post(settings.Url!.TrimEnd('/') + "/", new
        {
            settings.Topic,
            Title = Truncate(m.Heading, 250),
            Message = Truncate(m.Text, 2000),
            Priority = m.Failed ? 4 : 3,
            Tags = new[] { m.Failed ? "warning" : "clapper" },
            Icon = m.PosterUrl,
        });
        if (settings.Token is not null) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {settings.Token}");
        return request;
    }

    private static HttpRequestMessage Gotify(NotificationAgentSettings settings, NotificationMessage m)
    {
        var extras = m.PosterUrl is null ? null : new Dictionary<string, object> { ["client::notification"] = new Dictionary<string, string> { ["bigImageUrl"] = m.PosterUrl } };
        var request = Post(settings.Url!.TrimEnd('/') + "/message", new
        {
            Title = Truncate(m.Heading, 250),
            Message = Truncate(m.Text, 2000),
            Priority = m.Failed ? 8 : 5,
            Extras = extras,
        });
        request.Headers.TryAddWithoutValidation("X-Gotify-Key", settings.Token);
        return request;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : string.Concat(s.AsSpan(0, max - 1), "…");

    private static string EscapeHtml(string s) =>
        s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    private static string EscapeMarkdown(string s)
    {
        var escaped = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            if (c is '\\' or '*' or '_' or '~' or '`' or '|' or '[' or ']') escaped.Append('\\');
            escaped.Append(c);
        }

        return escaped.ToString();
    }
}
