using System.Text.Json.Nodes;
using Krakarr.Core.Plugins;

namespace Krakarr.Notifications.Gotify;

/// <summary>A message of an application: https://gotify.net/docs/pushmsg</summary>
public sealed class GotifyNotifications(IHttpClientFactory httpFactory) : HttpNotificationService(httpFactory)
{
    public override string Name => "gotify";
    public override string DisplayName => "Gotify";

    public override NotificationServiceDescriptor Descriptor { get; } = new(
        [
            new() { Key = "url", Label = "Server", Type = PluginFieldType.Url, Placeholder = "https://gotify.example.com", Required = true },
            new() { Key = "token", Label = "Application token", Type = PluginFieldType.Secret, Required = true },
        ],
        "In Gotify: Apps → Create application, then copy its token.");

    public override string? Problem(PluginValues settings) => HeaderProblem(settings.Text("token"));

    public override HttpRequestMessage Build(PluginValues settings, NotificationMessage message)
    {
        var body = new JsonObject
        {
            ["title"] = Truncate(message.Heading, 250),
            ["message"] = Truncate(message.Text, 2000),
            ["priority"] = message.Failed ? 8 : 5,
        };
        if (message.PosterUrl is { } poster)
            body["extras"] = new JsonObject { ["client::notification"] = new JsonObject { ["bigImageUrl"] = poster } };
        var request = Post(settings.Text("url")!.TrimEnd('/') + "/message", body);
        request.Headers.TryAddWithoutValidation("X-Gotify-Key", settings.Text("token"));
        return request;
    }
}
