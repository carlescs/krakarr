using System.Net;
using Krakarr.Core.Http;

namespace Krakarr.Subtitles;

/// <summary>HTTP plumbing for providers: errors come out as <see cref="SubtitleProviderException"/>.</summary>
public static class SubtitleHttp
{
    public const string UserAgent = "Krakarr v0.1.0";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>A client that gives up after 30 seconds. Plugins can't register a named client of their own, so it is set here.</summary>
    public static HttpClient CreateClient(IHttpClientFactory factory, string name)
    {
        var client = factory.CreateClient(name);
        client.Timeout = Timeout;
        return client;
    }

    public static HttpRequestMessage Get(string url, bool json = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        if (json) request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    /// <summary>Sends the request, reading only the headers; the caller reads the body bounded.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, string providerName, CancellationToken ct)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new SubtitleProviderException($"Cannot reach {providerName}: {PublicError.Describe(ex)}", ex);
        }
    }

    public static void EnsureSuccess(HttpResponseMessage response, string providerName)
    {
        if (response.IsSuccessStatusCode) return;
        throw response.StatusCode == HttpStatusCode.TooManyRequests
            ? new SubtitleProviderException($"{providerName} rate limit reached")
            : new SubtitleProviderException($"{providerName} request failed with HTTP {(int)response.StatusCode}");
    }

    /// <summary>
    /// Whether <paramref name="link"/> is on the same server as <paramref name="baseUrl"/>, or an https address on one of
    /// <paramref name="domains"/> or their subdomains.
    /// </summary>
    public static bool IsTrustedLink(string link, string baseUrl, string[] domains)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)) return false;
        var own = new Uri(baseUrl);
        if (uri.Scheme == own.Scheme && uri.Authority.Equals(own.Authority, StringComparison.OrdinalIgnoreCase)) return true;
        return uri.Scheme == Uri.UriSchemeHttps && Array.Exists(domains, d =>
            uri.Host.Equals(d, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Downloads a subtitle (bounded) and picks the file out of it when it is a zip archive.</summary>
    public static async Task<SubtitleContent> DownloadAsync(HttpClient client, string url, SubtitleCandidate candidate, string providerName, CancellationToken ct)
    {
        using var request = Get(url);
        using var response = await SendAsync(client, request, providerName, ct);
        return await ReadSubtitleAsync(response, candidate, providerName, ct);
    }

    /// <summary>Reads the answer to a download (bounded) and picks the file out of it when it is a zip archive.</summary>
    public static async Task<SubtitleContent> ReadSubtitleAsync(HttpResponseMessage response, SubtitleCandidate candidate, string providerName, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw new SubtitleProviderException($"{providerName} subtitle download failed with HTTP {(int)response.StatusCode}");

        byte[] bytes;
        try
        {
            bytes = await response.Content.ReadAsByteArrayAsync(BoundedContent.MaxSubtitleBytes, ct);
        }
        catch (ResponseTooLargeException ex)
        {
            throw new SubtitleProviderException($"{providerName} subtitle download failed: {ex.Message}");
        }

        return SubtitleArchive.Extract(bytes, candidate, providerName);
    }
}
