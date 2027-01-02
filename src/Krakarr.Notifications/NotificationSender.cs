using System.Net;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Krakarr.Core.Telemetry;

namespace Krakarr.Notifications;

/// <param name="Retry">Worth trying again: the service was unreachable, overloaded or asked to slow down.</param>
/// <param name="RetryAfter">How long the service asked to wait.</param>
public sealed record NotificationDelivery(bool Delivered, string? Problem = null, bool Retry = false, TimeSpan? RetryAfter = null);

/// <summary>Delivers a message to one agent, once.</summary>
public sealed class NotificationSender(IHttpClientFactory httpFactory)
{
    public const string HttpClientName = "notifications";

    /// <summary>Error answers are short JSON objects; anything longer isn't one.</summary>
    private const long MaxErrorBytes = 16 * 1024;

    private const int MaxReasonLength = 200;

    public async Task<NotificationDelivery> SendAsync(NotificationAgentType type, NotificationAgentSettings settings, NotificationMessage message, CancellationToken ct)
    {
        if (NotificationRequests.Problem(type, settings) is { } problem) return new(false, problem);
        try
        {
            using var request = NotificationRequests.Build(type, settings, message);
            request.Options.Set(KrakarrTelemetry.Untraced, true);
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return new(true);

            var reason = type == NotificationAgentType.Webhook ? null : await ReasonAsync(response, ct);
            return new(false, $"{type} answered HTTP {(int)response.StatusCode}" + (reason is null ? string.Empty : $": {reason}"),
                response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500,
                response.Headers.RetryAfter?.Delta);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new(false, PublicError.Describe(ex), Retry: true);
        }
    }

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
                    return reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or ResponseTooLargeException)
        {
            // No readable reason: the status code has to do.
        }

        return null;
    }
}
