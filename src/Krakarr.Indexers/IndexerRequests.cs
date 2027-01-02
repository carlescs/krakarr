using System.Net;

namespace Krakarr.Indexers;

/// <summary>
/// Sends indexer and Prowlarr requests. They carry an API key, so redirects are only followed on the same host, and never
/// from https to http: the key must not end up with whoever an indexer points at. Plugins send theirs through it too.
/// </summary>
public static class IndexerRequests
{
    /// <summary>The HTTP client for <see cref="IHttpClientFactory"/>: it follows no redirects and stays away from blocked addresses.</summary>
    public const string HttpClientName = "indexers";

    private const int MaxRedirects = 5;

    /// <param name="create">Builds the request for a URL; called again for each redirect.</param>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, Uri url, Func<Uri, HttpRequestMessage> create, CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            using var request = create(url);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location) return response;

            response.Dispose();
            var target = location.IsAbsoluteUri ? location : new Uri(url, location);
            if (!KeepsKeySafe(url, target))
            {
                // The origin only: the rest of the address may repeat the API key.
                var origin = target.Scheme is "http" or "https" ? target.GetLeftPart(UriPartial.Authority) : "another address";
                throw new IndexerException($"Redirected to {origin}, which isn't followed because the request carries the API key. If that is the right address, use it as the URL.");
            }

            if (hop == MaxRedirects) throw new IndexerException("Too many redirects");
            url = target;
        }
    }

    /// <summary>Same host, on the same scheme and port or upgraded from http to https.</summary>
    internal static bool KeepsKeySafe(Uri from, Uri to) =>
        string.Equals(from.Host, to.Host, StringComparison.OrdinalIgnoreCase)
        && ((from.Scheme == to.Scheme && from.Port == to.Port) || (from.Scheme == Uri.UriSchemeHttp && to.Scheme == Uri.UriSchemeHttps));

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.Moved or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
}
