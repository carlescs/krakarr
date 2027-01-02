using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Krakarr.Core.Plugins;

namespace Krakarr.Notifications.Telegram;

/// <summary>
/// A text message (4096 characters at most) that shows the poster as its link preview. Unlike a photo message, it still arrives
/// when Telegram can't load the picture.
/// </summary>
public sealed partial class TelegramNotifications(IHttpClientFactory httpFactory) : HttpNotificationService(httpFactory)
{
    [GeneratedRegex("^[0-9]+:[A-Za-z0-9_-]+$", RegexOptions.None, 1000)]
    private static partial Regex BotToken();

    [GeneratedRegex("^(-?[0-9]+|@[A-Za-z0-9_]+)$", RegexOptions.None, 1000)]
    private static partial Regex ChatId();

    public override string Name => "telegram";
    public override string DisplayName => "Telegram";

    public override NotificationServiceDescriptor Descriptor { get; } = new(
        [
            new() { Key = "token", Label = "Bot token", Type = PluginFieldType.Secret, Placeholder = "123456:ABC-DEF…", Required = true },
            new() { Key = "chatId", Label = "Chat id", Placeholder = "123456789 or @channel", Required = true },
        ],
        "Create a bot with @BotFather, which gives you its token, then send the bot a message or add it to your group or channel.");

    public override string? Problem(PluginValues settings)
    {
        if (!BotToken().IsMatch(settings.Text("token") ?? string.Empty)) return "Enter the bot token BotFather gave you, like 123456:ABC-DEF";
        return ChatId().IsMatch(settings.Text("chatId") ?? string.Empty) ? null : "Enter the chat id (a number), or a channel's @name";
    }

    public override HttpRequestMessage Build(PluginValues settings, NotificationMessage message) =>
        Post($"https://api.telegram.org/bot{settings.Text("token")}/sendMessage", new JsonObject
        {
            ["chat_id"] = settings.Text("chatId"),
            ["parse_mode"] = "HTML",
            ["text"] = $"<b>{EscapeHtml(Truncate(message.Heading, 500))}</b>\n{EscapeHtml(Truncate(message.Text, 2000))}",
            ["link_preview_options"] = message.PosterUrl is { } poster
                ? new JsonObject { ["url"] = poster, ["prefer_small_media"] = true }
                : new JsonObject { ["is_disabled"] = true },
        });

    private static string EscapeHtml(string s) =>
        s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
