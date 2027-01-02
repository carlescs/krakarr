using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Krakarr.Core.Http;
using Krakarr.Core.Plugins;
using Krakarr.Downloads.Clients;

namespace Krakarr.Downloads.QBittorrent;

internal sealed record QbtLogin(string Url, string? Username, string? Password, string? ApiKey)
{
    public static QbtLogin From(PluginValues settings) =>
        new(settings.Text("url")!.Trim(), settings.Text("username"), settings.Text("password"), settings.Text("apiKey")?.Trim());

    /// <summary>With an API key requests carry it instead of the cookie of a login.</summary>
    public bool UsesApiKey => !string.IsNullOrEmpty(ApiKey);
}

/// <summary>
/// Minimal qBittorrent WebUI API v2 client. With an API key (qBittorrent 5.2+) every request carries it as a bearer
/// token. Otherwise it handles the SID cookie itself, logs in lazily and re-authenticates once when a call is rejected with 403.
/// </summary>
internal sealed class QBittorrentApi(IHttpClientFactory httpFactory, QbtLogin login) : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>A torrent takes about 1.5 KB in the list, and a piece two bytes in the piece map.</summary>
    private const long MaxJsonBytes = 64 * 1024 * 1024;

    /// <summary>For answers in plain text, such as versions.</summary>
    private const long MaxTextBytes = 64 * 1024;

    private readonly Uri _base = new(login.Url.TrimEnd('/') + "/");
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private string? _sid;
    private bool _loggedIn;
    private Version? _webApiVersion;

    public QbtLogin Login => login;

    /// <summary>Opens a cookie session. A no-op with an API key, which authenticates every request on its own.</summary>
    public async Task LoginAsync(CancellationToken ct = default)
    {
        if (login.UsesApiKey)
        {
            _loggedIn = true;
            return;
        }

        await _loginLock.WaitAsync(ct);
        try
        {
            await TimedAsync(async token =>
            {
                using var request = FormRequest("api/v2/auth/login", new() { ["username"] = login.Username ?? string.Empty, ["password"] = login.Password ?? string.Empty });
                using var response = await SendOnceAsync(request, token);
                CheckLogin(response.StatusCode, await ReadTextAsync(response, token));
                _sid = SessionOf(response) ?? _sid;
                _loggedIn = true;
                return true;
            }, ct);
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private static void CheckLogin(HttpStatusCode status, string body)
    {
        if (status == HttpStatusCode.Forbidden) throw new DownloadClientException("qBittorrent refused the login (IP banned after too many failed attempts?)");
        if ((int)status is < 200 or > 299) throw new DownloadClientException($"qBittorrent login failed with HTTP {(int)status}");
        if (IsFailure(body)) throw new DownloadClientException("qBittorrent rejected the username or password");
    }

    private static string? SessionOf(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies)) return null;
        foreach (var cookie in cookies)
        {
            var pair = cookie.Split(';', 2)[0].Split('=', 2);
            if (pair.Length == 2 && pair[0].Trim().Equals("SID", StringComparison.OrdinalIgnoreCase)) return pair[1].Trim();
        }

        return null;
    }

    /// <summary>The API answers "Fails." with status 200.</summary>
    private static bool IsFailure(string body) => body.Equals("Fails.", StringComparison.OrdinalIgnoreCase);

    public Task<string> GetVersionAsync(CancellationToken ct = default) => SendAsync(() => Get("api/v2/app/version"), ReadTextAsync, ct);

    public async Task<Version> GetWebApiVersionAsync(CancellationToken ct = default) =>
        _webApiVersion ??= Version.TryParse(await SendAsync(() => Get("api/v2/app/webapiVersion"), ReadTextAsync, ct), out var version) ? version : new Version(2, 0);

    public async Task<IReadOnlyList<ClientDownload>> GetTorrentsAsync(string tag, CancellationToken ct = default)
    {
        using var list = await GetJsonAsync($"api/v2/torrents/info?tag={Uri.EscapeDataString(tag)}", ct);
        // Defence in depth: never surface a torrent that does not actually carry our tag.
        return Items(list).Where(t => QbtTorrent.HasTag(t, tag)).Select(QbtTorrent.Read).ToList();
    }

    public async Task<IReadOnlyList<ClientFile>> GetFilesAsync(string hash, CancellationToken ct = default)
    {
        using var list = await GetJsonAsync($"api/v2/torrents/files?hash={Uri.EscapeDataString(hash)}", ct);
        return Items(list).Select(f => new ClientFile(QbtJson.Str(f, "name") ?? string.Empty, QbtJson.Long(f, "size") ?? 0)).ToList();
    }

    private static IEnumerable<JsonElement> Items(JsonDocument list) => list.RootElement.ValueKind == JsonValueKind.Array ? list.RootElement.EnumerateArray() : [];

    public Task<JsonDocument> GetJsonAsync(string relativeUrl, CancellationToken ct = default) =>
        SendAsync(() => Get(relativeUrl), async (response, token) =>
        {
            await using var body = await response.Content.ReadAsBoundedStreamAsync(MaxJsonBytes, token);
            return await JsonDocument.ParseAsync(body, cancellationToken: token);
        }, ct);

    public Task CreateTagAsync(string tag, CancellationToken ct = default) => PostFormAsync("api/v2/torrents/createTags", new() { ["tags"] = tag }, ct);

    public async Task CreateCategoryAsync(string category, CancellationToken ct = default)
    {
        // 409 = category already exists (or invalid name); both are fine to ignore here.
        var status = await SendAsync(() => FormRequest("api/v2/torrents/createCategory", new() { ["category"] = category }),
            (response, _) => Task.FromResult(response.StatusCode), ct, ensureSuccess: false);
        if (status != HttpStatusCode.Conflict && (int)status is < 200 or > 299)
            throw new DownloadClientException($"qBittorrent could not create category '{category}' (HTTP {(int)status})");
    }

    public async Task AddAsync(NewDownload torrent, string tag, CancellationToken ct = default)
    {
        var body = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "api/v2/torrents/add")) { Content = AddForm(torrent, tag) }, ReadTextAsync, ct);
        if (IsFailure(body)) throw new DownloadClientException("qBittorrent refused to add the torrent (invalid or duplicate?)");
    }

    private static MultipartFormDataContent AddForm(NewDownload torrent, string tag)
    {
        var form = new MultipartFormDataContent();
        AddSource(form, torrent);
        form.Add(TextPart(tag), "tags");
        if (!string.IsNullOrWhiteSpace(torrent.Category)) form.Add(TextPart(torrent.Category), "category");
        if (!string.IsNullOrWhiteSpace(torrent.SavePath)) form.Add(TextPart(torrent.SavePath), "savepath");
        if (torrent.Paused)
        {
            form.Add(TextPart("true"), "paused");   // qBittorrent 4.x
            form.Add(TextPart("true"), "stopped");  // qBittorrent 5.x
        }

        if (torrent.SeedRatio is { } ratio) form.Add(TextPart(ShareLimit(ratio)), "ratioLimit");
        if (torrent.SeedMinutes is { } minutes) form.Add(TextPart(ShareLimit(minutes)), "seedingTimeLimit");
        return form;
    }

    private static void AddSource(MultipartFormDataContent form, NewDownload torrent)
    {
        if (torrent.Magnet is not null)
        {
            form.Add(TextPart(torrent.Magnet), "urls");
            return;
        }

        var file = new ByteArrayContent(torrent.File ?? throw new DownloadClientException("qBittorrent needs a magnet link or a torrent file"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");
        form.Add(file, "torrents", "krakarr.torrent");
    }

    /// <summary>In qBittorrent -1 is "no limit", and a limit of 0 would stop the torrent at once.</summary>
    private static string ShareLimit(double limit) => limit > 0 ? limit.ToString(CultureInfo.InvariantCulture) : "-1";

    public async Task PauseAsync(string hash, CancellationToken ct = default) =>
        await PostFormAsync($"api/v2/torrents/{(await UsesStopStartAsync(ct) ? "stop" : "pause")}", new() { ["hashes"] = hash }, ct);

    public async Task ResumeAsync(string hash, CancellationToken ct = default) =>
        await PostFormAsync($"api/v2/torrents/{(await UsesStopStartAsync(ct) ? "start" : "resume")}", new() { ["hashes"] = hash }, ct);

    public Task DeleteAsync(string hash, bool deleteFiles, CancellationToken ct = default) =>
        PostFormAsync("api/v2/torrents/delete", new() { ["hashes"] = hash, ["deleteFiles"] = deleteFiles ? "true" : "false" }, ct);

    /// <summary>qBittorrent 5 (WebAPI 2.11) renamed pause/resume to stop/start.</summary>
    private async Task<bool> UsesStopStartAsync(CancellationToken ct) => await GetWebApiVersionAsync(ct) >= new Version(2, 11);

    // ---- Requests ---------------------------------------------------------------------------

    /// <summary>A plain-text multipart field (what <see cref="StringContent"/> sends), for the WebUI API rather than a page.</summary>
    private static ByteArrayContent TextPart(string value)
    {
        var part = new ByteArrayContent(Encoding.UTF8.GetBytes(value));
        part.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
        return part;
    }

    private HttpRequestMessage Get(string relativeUrl) => new(HttpMethod.Get, new Uri(_base, relativeUrl));

    private HttpRequestMessage FormRequest(string relativeUrl, Dictionary<string, string> values) =>
        new(HttpMethod.Post, new Uri(_base, relativeUrl)) { Content = new FormUrlEncodedContent(values) };

    private Task PostFormAsync(string relativeUrl, Dictionary<string, string> values, CancellationToken ct) =>
        SendAsync(() => FormRequest(relativeUrl, values), (_, _) => Task.FromResult(true), ct);

    private static async Task<string> ReadTextAsync(HttpResponseMessage response, CancellationToken ct) =>
        Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(MaxTextBytes, ct)).Trim();

    /// <summary>Sends a request in the session and reads its answer.</summary>
    /// <param name="create">Creates the request, again for a second try.</param>
    /// <param name="read">Gets the answer with only its headers read.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <param name="ensureSuccess">Fail on any status that isn't a success, instead of handing it to <paramref name="read"/>.</param>
    private async Task<T> SendAsync<T>(Func<HttpRequestMessage> create, Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken ct, bool ensureSuccess = true)
    {
        if (!_loggedIn) await LoginAsync(ct);

        var (expired, answer) = await TryAsync(create, read, ensureSuccess, retry: !login.UsesApiKey, ct);
        if (!expired) return answer!;

        _loggedIn = false;
        await LoginAsync(ct);
        return (await TryAsync(create, read, ensureSuccess, retry: false, ct)).Answer!;
    }

    /// <summary>One try; <c>Expired</c> when it is worth another one after a new login.</summary>
    private Task<(bool Expired, T? Answer)> TryAsync<T>(Func<HttpRequestMessage> create, Func<HttpResponseMessage, CancellationToken, Task<T>> read, bool ensureSuccess, bool retry, CancellationToken ct) =>
        TimedAsync<(bool, T?)>(async token =>
        {
            using var request = create();
            if (_sid is not null) request.Headers.Add("Cookie", $"SID={_sid}");
            if (login.UsesApiKey) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.ApiKey);
            using var response = await SendOnceAsync(request, token);

            if (login.UsesApiKey && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new DownloadClientException("qBittorrent rejected the API key (API keys need qBittorrent 5.2 or later)");
            if (retry && response.StatusCode == HttpStatusCode.Forbidden) return (true, default);
            if (ensureSuccess && !response.IsSuccessStatusCode)
                throw new DownloadClientException($"qBittorrent request {request.RequestUri} failed with HTTP {(int)response.StatusCode}");
            return (false, await read(response, token));
        }, ct);

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Referrer = _base; // qBittorrent's CSRF protection compares it with its own host
        return await httpFactory.CreateClient(DownloadClientHttp.ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    /// <summary>Runs a request including reading its answer, turning network failures and timeouts into <see cref="DownloadClientException"/>.</summary>
    private async Task<T> TimedAsync<T>(Func<CancellationToken, Task<T>> send, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            return await send(timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new DownloadClientException($"Cannot reach qBittorrent at {_base}: {PublicError.Describe(ex)}", ex);
        }
        catch (JsonException ex)
        {
            throw new DownloadClientException($"qBittorrent at {_base} answered something else than expected. Is this the address of its WebUI?", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DownloadClientException($"qBittorrent at {_base} timed out", ex);
        }
    }

    public void Dispose() => _loginLock.Dispose();
}
