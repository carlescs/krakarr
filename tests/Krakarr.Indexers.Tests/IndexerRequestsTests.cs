using Krakarr.Indexers.Torznab;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Krakarr.Core.Http;

namespace Krakarr.Indexers.Tests;

public sealed class IndexerRequestsTests
{
    private sealed class Redirects(Func<Uri, string?> location) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (location(request.RequestUri!) is { } target)
            {
                response.StatusCode = HttpStatusCode.Found;
                response.Headers.Location = new Uri(target, UriKind.RelativeOrAbsolute);
            }

            return Task.FromResult(response);
        }
    }

    private static Task<HttpResponseMessage> SendAsync(Redirects handler, string url) =>
        IndexerRequests.SendAsync(new HttpClient(handler), new Uri(url), u => new HttpRequestMessage(HttpMethod.Get, u), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Follows_redirects_on_the_same_host()
    {
        var handler = new Redirects(u => (u.Scheme, u.AbsolutePath) switch
        {
            ("http", _) => "https://idx.test/api?apikey=k",
            (_, "/api") => "/v2/api?apikey=k",
            _ => null,
        });
#pragma warning disable S5332 // plain http on purpose: the upgrade to https is what is tested, against a fake handler
        using var response = await SendAsync(handler, "http://idx.test/api?apikey=k");
#pragma warning restore S5332
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://idx.test/v2/api?apikey=k", handler.Requests[^1].ToString());
    }

    [Theory]
    [InlineData("https://evil.test/api?apikey=secret")]
#pragma warning disable S5332 // plain http on purpose: the downgrade must be refused
    [InlineData("http://idx.test/api?apikey=secret")] // downgrade
#pragma warning restore S5332
    [InlineData("https://idx.test:8443/api?apikey=secret")]
    [InlineData("magnet:?xt=secret")]
    public async Task Never_sends_the_key_elsewhere(string target)
    {
        var handler = new Redirects(_ => target);
        var error = await Assert.ThrowsAsync<IndexerException>(() => SendAsync(handler, "https://idx.test/api?apikey=secret"));
        Assert.Single(handler.Requests);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public async Task Gives_up_on_a_redirect_loop()
    {
        var handler = new Redirects(_ => "/api");
        await Assert.ThrowsAsync<IndexerException>(() => SendAsync(handler, "https://idx.test/api"));
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task Xml_with_a_dtd_is_refused()
    {
        const string bomb = """<?xml version="1.0"?><!DOCTYPE r [<!ENTITY a "aaaa"><!ENTITY b "&a;&a;">]><rss><channel>&b;</channel></rss>""";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(bomb));
        await Assert.ThrowsAsync<IndexerException>(() => TorznabParser.LoadAsync(stream, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("fe80::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("::1", false)]
    public void Only_link_local_addresses_are_blocked(string address, bool blocked) =>
        Assert.Equal(blocked, OutboundConnections.IsBlocked(IPAddress.Parse(address)));

    [Fact]
    public async Task The_handler_refuses_link_local_addresses_and_reaches_others()
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = OutboundConnections.CreateHandler();
        handler.UseProxy = false;
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("https://169.254.169.254/latest/meta-data", ct));
        Assert.Contains("link-local", PublicError.Describe(error));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var request = http.GetAsync($"http://127.0.0.1:{port}/", ct);
        using (var server = await listener.AcceptTcpClientAsync(ct))
        {
            await server.GetStream().WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
            Assert.Equal(HttpStatusCode.NoContent, (await request).StatusCode);
        }

        listener.Stop();
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://127.0.0.1:{port}/", ct));
        Assert.Equal("connection refused", PublicError.Describe(refused)); // no address or port
    }

    [Fact]
    public void System_messages_are_replaced_and_own_ones_kept()
    {
        Assert.Equal("permission denied", PublicError.Describe(new UnauthorizedAccessException("Access to the path '/config/x' is denied.")));
        Assert.Equal("the disk is full", PublicError.Describe(new IOException("No space left on device : '/data/x'", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28)));
        Assert.Equal("Destination already exists: a.mkv", PublicError.Describe(new IOException("Destination already exists: a.mkv")));
        Assert.Equal("Plex answered HTTP 401", PublicError.Describe(new HttpRequestException("Plex answered HTTP 401", null, HttpStatusCode.Unauthorized)));
        Assert.Equal("the request failed", PublicError.Describe(new HttpRequestException("secret.internal:8080")));
    }
}
