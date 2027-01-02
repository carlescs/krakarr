using System.Globalization;
using System.Net;
using System.Text.Json;
using Krakarr.Core.Http;

namespace Krakarr.Subtitles.OpenSubtitles;

/// <summary>
/// Remembers when OpenSubtitles told us to back off, shared by every request: after a 429 nothing is
/// sent until the rate limit resets, and after the daily download quota is used up (406 on <c>POST /download</c>) no
/// download is requested until the quota renews. Searching keeps working while only the download quota is exhausted.
/// </summary>
internal sealed class OpenSubtitlesBackoff(TimeProvider time)
{
    /// <summary>Wait used after a 429 without Retry-After / ratelimit-reset headers.</summary>
    private static readonly TimeSpan DefaultRateLimitWait = TimeSpan.FromSeconds(10);
    /// <summary>Wait used after a quota 406 whose body does not say when the quota renews.</summary>
    private static readonly TimeSpan DefaultQuotaWait = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(24);

    private long _requestsUntilTicks;
    private long _downloadsUntilTicks;

    /// <summary>No request at all before this time (rate limited), or null.</summary>
    public DateTimeOffset? RequestsBlockedUntil => Active(ref _requestsUntilTicks);

    /// <summary>No download before this time (daily quota used up, or rate limited), or null.</summary>
    public DateTimeOffset? DownloadsBlockedUntil => Max(Active(ref _downloadsUntilTicks), RequestsBlockedUntil);

    private void BlockRequests(TimeSpan wait) => Extend(ref _requestsUntilTicks, wait);

    private void BlockDownloads(TimeSpan wait) => Extend(ref _downloadsUntilTicks, wait);

    /// <summary>Fails fast, with nothing sent, while OpenSubtitles wants us to wait.</summary>
    public void ThrowIfBlocked(HttpRequestMessage request)
    {
        if (RequestsBlockedUntil is { } requests)
            throw new SubtitleRateLimitException($"OpenSubtitles rate limit reached; paused until {requests.ToLocalTime():HH:mm:ss}", requests);
        if (IsDownloadRequest(request) && DownloadsBlockedUntil is { } downloads)
            throw new SubtitleRateLimitException($"OpenSubtitles download quota reached; downloads paused until {downloads.ToLocalTime():g}", downloads);
    }

    /// <summary>Starts the wait when the response reports a rate limit or an exhausted download quota.</summary>
    public async Task ObserveAsync(HttpRequestMessage request, HttpResponseMessage response, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (response.StatusCode == HttpStatusCode.TooManyRequests) BlockRequests(RateLimitWait(response, now));
        else if (response.StatusCode == HttpStatusCode.NotAcceptable && IsDownloadRequest(request)) BlockDownloads(await QuotaWaitAsync(response, now, ct));
    }

    private DateTimeOffset? Active(ref long ticks)
    {
        var value = Interlocked.Read(ref ticks);
        return value > time.GetUtcNow().UtcTicks ? new DateTimeOffset(value, TimeSpan.Zero) : null;
    }

    private void Extend(ref long ticks, TimeSpan wait)
    {
        if (wait <= TimeSpan.Zero) wait = TimeSpan.FromSeconds(1);
        else if (wait > MaxWait) wait = MaxWait;
        var until = (time.GetUtcNow() + wait).UtcTicks;
        long current;
        do
        {
            current = Interlocked.Read(ref ticks);
            if (current >= until) return;
        } while (Interlocked.CompareExchange(ref ticks, until, current) != current);
    }

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) => (a, b) switch
    {
        (null, _) => b,
        (_, null) => a,
        _ => a > b ? a : b,
    };

    private static bool IsDownloadRequest(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath.EndsWith("/download", StringComparison.Ordinal) == true;

    /// <summary>How long a 429 asks us to wait: Retry-After, then ratelimit-reset (seconds), then a default.</summary>
    private static TimeSpan RateLimitWait(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta) return delta;
            if (retryAfter.Date is { } date) return date - now;
        }

        if (response.Headers.TryGetValues("ratelimit-reset", out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            return TimeSpan.FromSeconds(seconds);

        return DefaultRateLimitWait;
    }

    /// <summary>How long a quota 406 asks us to wait, from its <c>reset_time_utc</c>, or a default.</summary>
    private static async Task<TimeSpan> QuotaWaitAsync(HttpResponseMessage response, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            // Read the (small) error body, then put it back so the provider can still report the API's message.
            var original = response.Content;
            var body = await original.ReadAsByteArrayAsync(64 * 1024, ct);
            response.Content = new ByteArrayContent(body);
            foreach (var header in original.Headers) response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            original.Dispose();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("reset_time_utc", out var reset)
                && reset.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(reset.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                return at - now;
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            // No readable reset time in the body: fall back to the default wait below.
        }

        return DefaultQuotaWait;
    }
}
