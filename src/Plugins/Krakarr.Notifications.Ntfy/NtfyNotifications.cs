using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Krakarr.Core.Plugins;

namespace Krakarr.Notifications.Ntfy;

/// <summary>Published as JSON to the server's root, as the topic's own URL only takes ASCII titles: https://docs.ntfy.sh/publish/#publish-as-json</summary>
public sealed partial class NtfyNotifications(IHttpClientFactory httpFactory) : HttpNotificationService(httpFactory)
{
    private const string PublicServer = "https://ntfy.sh";

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.None, 1000)]
    private static partial Regex Topic();

    public override string Name => "ntfy";
    public override string DisplayName => "ntfy";

    public override NotificationServiceDescriptor Descriptor { get; } = new(
        [
            new() { Key = "url", Label = "Server", Type = PluginFieldType.Url, Placeholder = PublicServer, Default = PublicServer },
            new() { Key = "topic", Label = "Topic", Required = true },
            new() { Key = "token", Label = "Access token", Type = PluginFieldType.Secret, Hint = "Optional." },
        ],
        "Subscribe to the topic in the ntfy app. On the public server anyone who knows a topic can read it, so pick one that is hard to guess.");

    public override string? Problem(PluginValues settings) =>
        Topic().IsMatch(settings.Text("topic") ?? string.Empty) ? HeaderProblem(settings.Text("token")) : "Enter the ntfy topic: letters, digits, - and _";

    public override HttpRequestMessage Build(PluginValues settings, NotificationMessage message)
    {
        var body = new JsonObject
        {
            ["topic"] = settings.Text("topic"),
            ["title"] = Truncate(message.Heading, 250),
            ["message"] = Truncate(message.Text, 2000),
            ["priority"] = message.Failed ? 4 : 3,
            ["tags"] = new JsonArray(message.Failed ? "warning" : "clapper"),
        };
        if (message.PosterUrl is { } poster) body["icon"] = poster;
        var request = Post((settings.Text("url") ?? PublicServer).TrimEnd('/') + "/", body);
        if (settings.Text("token") is { } token) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return request;
    }
}
