using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Krakarr.Core.Http;

namespace Krakarr.Downloads.Direct;

public enum DirectFailure
{
    /// <summary>Worth trying again later: timeouts, dropped connections, a busy server.</summary>
    Transient,
    /// <summary>The server said no (not found, forbidden…). Given up on after a few tries.</summary>
    Refused,
    /// <summary>The remote file is no longer the one that was partly fetched: start over.</summary>
    Changed,
    /// <summary>Trying again won't help (disk full, wrong checksum).</summary>
    Fatal,
}

public sealed class DirectDownloadException(DirectFailure kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public DirectFailure Kind { get; } = kind;
    /// <summary>The server is there but busy or slow, so a download may be added although it can't start yet.</summary>
    public bool ServerBusy { get; init; }
    /// <summary>How long the server asked to be left alone.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>What a server tells about a file before it is fetched.</summary>
public sealed record DirectFileInfo(string FileName, long? Length, bool Ranges, string? ETag, DateTimeOffset? LastModified);

public sealed record DirectTransferOptions
{
    /// <summary>How often the engine starts waiting downloads, measures speeds and publishes the list.</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Longest wait for response headers.</summary>
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>A connection that sends nothing for this long is dropped and opened again.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Wait after the first failure; doubles with each one after it.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Failures in a row, without a byte received, before a run gives its slot to another download.</summary>
    public int MaxFailures { get; init; } = 5;
    /// <summary>Ranges are never split into parts smaller than this: a new connection costs more than it gains.</summary>
    public long MinSegmentBytes { get; init; } = 2 * 1024 * 1024;
    /// <summary>How often progress is flushed to disk and stored.</summary>
    public TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>After connections were given up because the server refused them, try one again after this long (then twice as long…).</summary>
    public TimeSpan RegrowDelay { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>Waits between runs of a download whose server can't be reached; the last one repeats.</summary>
    public IReadOnlyList<TimeSpan> RunDelays { get; init; } =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15)];
}

/// <summary>Sends the requests of one download: follows redirects, adds credentials and turns failures into <see cref="DirectDownloadException"/>.</summary>
public sealed class DirectSource
{
    private const int MaxRedirects = 10;

    private readonly HttpClient _http;
    private readonly DirectTransferOptions _options;
    private readonly Uri _url;
    private readonly AuthenticationHeaderValue? _authorization;
    /// <summary>Where the redirects led last time; forgotten when it stops working, as signed links expire.</summary>
    private volatile Uri? _resolved;

    public DirectSource(HttpClient http, string url, DirectTransferOptions options)
    {
        _http = http;
        _options = options;
        var uri = ParseUrl(url);
        if (uri.UserInfo.Length > 0)
        {
            var parts = uri.UserInfo.Split(':', 2);
            var credentials = $"{Uri.UnescapeDataString(parts[0])}:{(parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty)}";
            _authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        }

        _url = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri;
    }

    /// <exception cref="ArgumentException">Not an absolute http(s) address.</exception>
    public static Uri ParseUrl(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || !IsHttp(uri) || uri.Host.Length == 0)
        {
            throw new ArgumentException("Enter the full address of the file, starting with http:// or https://");
        }

        return uri.Fragment.Length == 0 ? uri : new UriBuilder(uri) { Fragment = string.Empty }.Uri;
    }

    /// <summary>The address as it may be shown: credentials and the query string (often a signed token) left out.</summary>
    public static string Redact(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return string.Empty;
        return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped) + (uri.Query.Length > 1 ? "?…" : string.Empty);
    }

    /// <summary>Asks for one byte, which tells the size, name and version of the file and whether the server can send parts of it.</summary>
    public async Task<DirectFileInfo> ProbeAsync(CancellationToken ct)
    {
        var (response, final) = await SendAsync(0, 0, null, allowRangeError: true, ct);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // An empty file has no first byte, and some servers refuse any range.
            response.Dispose();
            (response, final) = await SendAsync(null, null, null, allowRangeError: false, ct);
        }

        using (response)
        {
            var content = response.Content.Headers;
            var partial = response.StatusCode == HttpStatusCode.PartialContent;
            var range = content.ContentRange;
            var ranges = partial && range is { From: 0, HasLength: true };
            if (partial && !ranges && range?.From != 0) throw new DirectDownloadException(DirectFailure.Refused, "The server sent a part of the file that wasn't asked for");
            var partLength = ranges ? range!.Length : null;
            return new DirectFileInfo(
                DirectFileName.From(content.ContentDisposition, final, _url),
                partial ? partLength : content.ContentLength,
                ranges, StrongETag(response), content.LastModified);
        }
    }

    /// <summary>Opens the file from <paramref name="from"/> up to and including <paramref name="to"/>; null <paramref name="from"/> asks for all of it.</summary>
    /// <remarks>If-Range makes the server send the whole file (200) instead of a part when it has changed since.</remarks>
    public async Task<HttpResponseMessage> OpenAsync(long? from, long? to, DirectDownloadState state, CancellationToken ct)
    {
        return (await SendAsync(from, to, from is null ? null : IfRange(state), allowRangeError: false, ct)).Response;
    }

    private static RangeConditionHeaderValue? IfRange(DirectDownloadState state)
    {
        if (state.ETag is { } etag && EntityTagHeaderValue.TryParse(etag, out var tag)) return new RangeConditionHeaderValue(tag);
        return state.LastModified is { } modified ? new RangeConditionHeaderValue(modified) : null;
    }

    public static string? StrongETag(HttpResponseMessage response) => response.Headers.ETag is { IsWeak: false } tag ? tag.ToString() : null;

    private async Task<(HttpResponseMessage Response, Uri Final)> SendAsync(long? from, long? to, RangeConditionHeaderValue? ifRange, bool allowRangeError, CancellationToken ct)
    {
        if (_resolved is { } resolved)
        {
            try
            {
                return await FollowAsync(resolved, from, to, ifRange, allowRangeError, ct);
            }
            catch (DirectDownloadException ex) when (ex.Kind is DirectFailure.Refused or DirectFailure.Transient && !ex.ServerBusy)
            {
                _resolved = null; // expired or gone: ask the original address for a new one
            }
        }

        return await FollowAsync(_url, from, to, ifRange, allowRangeError, ct);
    }

    private async Task<(HttpResponseMessage Response, Uri Final)> FollowAsync(Uri url, long? from, long? to, RangeConditionHeaderValue? ifRange, bool allowRangeError, CancellationToken ct)
    {
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            var response = await GetAsync(url, from, to, ifRange, ct);
            try
            {
                if (RedirectOf(response, url) is { } next)
                {
                    response.Dispose();
                    url = next;
                    continue;
                }

                if (!(allowRangeError && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)) ThrowUnlessFile(response);
                if (url != _url) _resolved = url;
                return (response, url);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        throw new DirectDownloadException(DirectFailure.Refused, "The server redirects too many times");
    }

    /// <summary>Where a redirect leads; null when the response isn't one.</summary>
    private static Uri? RedirectOf(HttpResponseMessage response, Uri url)
    {
        var redirects = response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
        if (!redirects || response.Headers.Location is not { } location) return null;
        var next = location.IsAbsoluteUri ? location : new Uri(url, location);
        return IsHttp(next) ? next : throw new DirectDownloadException(DirectFailure.Refused, $"The server redirects to an unsupported address ({next.Scheme}:)");
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, long? from, long? to, RangeConditionHeaderValue? ifRange, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            // HTTP/2 would send every range over one connection, which is what several connections are meant to avoid.
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (from is not null)
        {
            request.Headers.Range = new RangeHeaderValue(from, to);
            request.Headers.IfRange = ifRange;
        }

        // Credentials are for the server they were entered for, not for wherever it redirects to.
        if (_authorization is not null && url.Scheme == _url.Scheme && url.Authority.Equals(_url.Authority, StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.Authorization = _authorization;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.ResponseTimeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DirectDownloadException(DirectFailure.Transient, "The server didn't answer in time", ex) { ServerBusy = true };
        }
        catch (HttpRequestException ex)
        {
            throw Describe(ex, url);
        }
    }

    private static DirectDownloadException Describe(HttpRequestException ex, Uri url)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case DirectDownloadException own:
                    return own;
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return new DirectDownloadException(DirectFailure.Transient, $"The server {url.Host} could not be found", ex);
                case System.Security.Authentication.AuthenticationException:
                    return new DirectDownloadException(DirectFailure.Refused, $"No secure connection to {url.Host}: {e.Message}", ex);
            }
        }

        return new DirectDownloadException(DirectFailure.Transient, $"Could not connect to {url.Host}: {PublicError.Describe(ex)}", ex);
    }

    /// <summary>Refuses error statuses, and web pages: what hosters send in place of the file when a link expired or needs a click.</summary>
    private static void ThrowUnlessFile(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
        {
            var described = $"The server answered {status} {response.ReasonPhrase}".TrimEnd();
            throw response.StatusCode switch
            {
                HttpStatusCode.RequestedRangeNotSatisfiable => new DirectDownloadException(DirectFailure.Changed, "The file on the server has changed"),
                HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or (HttpStatusCode)425 or >= HttpStatusCode.InternalServerError =>
                    new DirectDownloadException(DirectFailure.Transient, described) { ServerBusy = true, RetryAfter = RetryAfter(response) },
                HttpStatusCode.NotFound or HttpStatusCode.Gone => new DirectDownloadException(DirectFailure.Refused, $"The file is not on the server ({status})"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    new DirectDownloadException(DirectFailure.Refused, $"The server refuses access ({status}): the link may have expired or need a login"),
                _ => new DirectDownloadException(DirectFailure.Refused, described),
            };
        }

        var content = response.Content.Headers;
        if (content.ContentType?.MediaType is "text/html" or "application/xhtml+xml" && content.ContentDisposition is null)
        {
            throw new DirectDownloadException(DirectFailure.Refused, "The link opens a web page, not a file. Copy the address of the file itself.");
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? header?.Date - DateTimeOffset.UtcNow;
        return wait is { } w && w > TimeSpan.Zero ? w : null;
    }

    private static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
}
