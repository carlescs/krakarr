using System.Net;
using System.Text;
using System.Text.Json;
using Krakarr.Core.Plugins;

namespace Krakarr.MediaServers.Tests;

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

internal sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

internal sealed class ManualTime(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal static class Values
{
    public static PluginValues Of(params (string Key, string Value)[] values) => new(values.Select(v => KeyValuePair.Create(v.Key, JsonSerializer.SerializeToElement(v.Value))));
}
