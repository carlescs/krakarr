using System.Text.Json.Nodes;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;

namespace Krakarr.Notifications.Webhook;

/// <summary>The message as JSON, for the user's own server.</summary>
public sealed class WebhookNotifications(IHttpClientFactory httpFactory) : HttpNotificationService(httpFactory)
{
    public override string Name => "webhook";
    public override string DisplayName => "Webhook";

    public override NotificationServiceDescriptor Descriptor { get; } = new(
        [
            new() { Key = "url", Label = "URL", Type = PluginFieldType.Url, Placeholder = "https://example.com/hook", Required = true },
            new() { Key = "token", Label = "Authorization header", Type = PluginFieldType.Secret, Placeholder = "Bearer …", Hint = "Optional." },
        ],
        "Krakarr sends each event as JSON in a POST request.");

    protected override bool ShowsReason => false;

    public override string? Problem(PluginValues settings) => HeaderProblem(settings.Text("token"));

    public override HttpRequestMessage Build(PluginValues settings, NotificationMessage message)
    {
        var request = Post(settings.Text("url")!, new JsonObject
        {
            ["event"] = message.Test ? "Test" : message.Event.ToString(),
            ["mediaType"] = MediaTypeOf(message),
            ["title"] = message.Title,
            ["year"] = message.Year,
            ["episodes"] = message.Episodes,
            ["quality"] = message.Quality,
            ["release"] = message.Release,
            ["indexer"] = message.Indexer,
            ["details"] = message.Details,
            ["posterUrl"] = message.PosterUrl,
            ["movieId"] = message.MovieId,
            ["seriesId"] = message.SeriesId,
            ["date"] = message.Date,
        });
        if (settings.Text("token") is { } token) request.Headers.TryAddWithoutValidation("Authorization", token);
        return request;
    }

    private static string? MediaTypeOf(NotificationMessage m)
    {
        if (m.MovieId is not null) return nameof(MediaType.Movie);
        return m.SeriesId is not null ? nameof(MediaType.Series) : null;
    }
}
