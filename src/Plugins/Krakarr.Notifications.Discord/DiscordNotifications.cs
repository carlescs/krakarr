using System.Text;
using System.Text.Json.Nodes;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;

namespace Krakarr.Notifications.Discord;

/// <summary>An embed: https://discord.com/developers/docs/resources/webhook#execute-webhook (limits: title 256, field 1024).</summary>
public sealed class DiscordNotifications(IHttpClientFactory httpFactory) : HttpNotificationService(httpFactory)
{
    private const int Green = 0x22C55E;
    private const int Blue = 0x3B82F6;
    private const int Red = 0xEF4444;

    private static readonly string[] Hosts = ["discord.com", "discordapp.com"];

    public override string Name => "discord";
    public override string DisplayName => "Discord";

    public override NotificationServiceDescriptor Descriptor { get; } = new(
        // The address is the secret: whoever has it can post.
        [new() { Key = "token", Label = "Webhook URL", Type = PluginFieldType.Secret, Placeholder = "https://discord.com/api/webhooks/…", Required = true }],
        "In Discord: channel settings → Integrations → Webhooks → New webhook → Copy webhook URL.");

    public override string? Problem(PluginValues settings) =>
        IsWebhook(settings.Text("token")) ? null : "Enter a Discord webhook URL (https://discord.com/api/webhooks/…)";

    private static bool IsWebhook(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && Hosts.Any(h => uri.Host == h || uri.Host.EndsWith("." + h, StringComparison.Ordinal))
        && uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal);

    public override HttpRequestMessage Build(PluginValues settings, NotificationMessage message)
    {
        var fields = message.Facts().Select(f => (JsonNode)new JsonObject
        {
            ["name"] = f.Name,
            ["value"] = Truncate(EscapeMarkdown(f.Value), 1024),
            ["inline"] = f.Name is "Quality" or "Indexer",
        });
        var embed = new JsonObject
        {
            ["title"] = Truncate(EscapeMarkdown(message.Heading), 256),
            ["color"] = Color(message),
            ["fields"] = new JsonArray([.. fields]),
            ["timestamp"] = message.Date,
        };
        if (message.PosterUrl is { } poster) embed["thumbnail"] = new JsonObject { ["url"] = poster };
        return Post(settings.Text("token")!, new JsonObject
        {
            ["username"] = "Krakarr",
            ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
            ["embeds"] = new JsonArray(embed),
        });
    }

    private static int Color(NotificationMessage m)
    {
        if (m.Failed) return Red;
        return m.Event == NotificationEvents.Grabbed ? Blue : Green;
    }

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
