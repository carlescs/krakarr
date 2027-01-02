using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Krakarr.Core.Http;
using Krakarr.Core.Plugins;
using Krakarr.Core.Telemetry;

namespace Krakarr.Notifications;

/// <summary>A service that takes each message as one HTTP request, and tells what went wrong in a JSON answer.</summary>
public abstract class HttpNotificationService(IHttpClientFactory httpFactory) : INotificationService
{
    /// <summary>Follows no redirects, which would carry tokens to another server, and logs no addresses, as some hold a token.</summary>
    public const string HttpClientName = "notifications";

    /// <summary>Error answers are short JSON objects; anything longer isn't one.</summary>
    private const long MaxErrorBytes = 16 * 1024;

    private const int MaxReasonLength = 200;

    public abstract string Name { get; }
    public abstract string DisplayName { get; }
    public abstract NotificationServiceDescriptor Descriptor { get; }

    public virtual string? Problem(PluginValues settings) => null;

    /// <summary>The request that delivers <paramref name="message"/>; the settings passed <see cref="Problem"/>.</summary>
    public abstract HttpRequestMessage Build(PluginValues settings, NotificationMessage message);

    /// <summary>False when the server could be anything, so that what it answers isn't shown.</summary>
    protected virtual bool ShowsReason => true;

    public async Task<NotificationDelivery> SendAsync(PluginValues settings, NotificationMessage message, CancellationToken ct = default)
    {
        try
        {
            using var request = Build(settings, message);
            request.Options.Set(KrakarrTelemetry.Untraced, true);
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return new(true);

            var reason = ShowsReason ? await ReasonAsync(response, ct) : null;
            return new(false, $"{DisplayName} answered HTTP {(int)response.StatusCode}" + (reason is null ? string.Empty : $": {reason}"),
                response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500,
                response.Headers.RetryAfter?.Delta);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new(false, PublicError.Describe(ex), Retry: true);
        }
    }

    /// <summary>
    /// A POST request with a JSON body. It takes a <see cref="JsonObject"/> rather than any object, as serializing a plugin's own types
    /// would keep them in the serializer's caches, and the plugin in memory.
    /// </summary>
    protected static HttpRequestMessage Post(string url, JsonObject body) =>
        new(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    /// <summary>Why a token can't be sent in a header, or null. Header values are printable ASCII; a line break could add headers.</summary>
    protected static string? HeaderProblem(string? value) =>
        value is null || value.All(c => c is >= ' ' and <= '~') ? null : "The token has characters that can't be sent";

    protected static string Truncate(string s, int max) => s.Length <= max ? s : string.Concat(s.AsSpan(0, max - 1), "…");

    /// <summary>What the service says is wrong ("chat not found"), under the name each of them gives it.</summary>
    private static async Task<string?> ReasonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var body = await response.Content.ReadAsBoundedStreamAsync(MaxErrorBytes, ct);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "errorDescription", "description", "message", "error" })
            {
                if (json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } reason)
                    return Truncate(reason, MaxReasonLength);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or ResponseTooLargeException)
        {
            // No readable reason: the status code has to do.
        }

        return null;
    }
}
