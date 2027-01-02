using System.Net;
using System.Text;

namespace Krakarr.Host.Tests;

/// <summary>Records every request and answers with <see cref="Respond"/> (404 when it returns null).</summary>
public sealed class FakeMediaServer : HttpMessageHandler
{
    public sealed record Call(HttpMethod Method, string PathAndQuery, string? Body, IReadOnlyDictionary<string, string> Headers);

    public List<Call> Calls { get; } = [];

    public Func<Call, HttpResponseMessage?> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var call = new Call(request.Method, request.RequestUri!.PathAndQuery, body, headers);
        lock (Calls) Calls.Add(call);
        return Respond(call) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public static HttpResponseMessage Xml(string xml) => new(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };

    public static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>Hands each request to the server its address names: the plugins share one HTTP client.</summary>
public sealed class MediaServerHosts(params (string Host, HttpMessageHandler Server)[] servers) : HttpMessageHandler
{
    private readonly Dictionary<string, HttpMessageInvoker> _servers = servers.ToDictionary(s => s.Host, s => new HttpMessageInvoker(s.Server, disposeHandler: false));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _servers.TryGetValue(request.RequestUri!.Host, out var server)
            ? server.SendAsync(request, cancellationToken)
            : throw new HttpRequestException(HttpRequestError.NameResolutionError);
}
