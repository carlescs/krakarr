using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Krakarr.Downloads.Tests;

/// <summary>A real HTTP server on a loopback port that serves one file, as badly as a test asks it to.</summary>
public sealed class FakeFileServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _active;

    private FakeFileServer(WebApplication app) => _app = app;

    public byte[] Content { get; set; } = [];
    public string ETag { get; set; } = "\"v1\"";
    public bool Ranges { get; set; } = true;
    public bool SendLength { get; set; } = true;
    public string ContentType { get; set; } = "video/x-matroska";
    public string? ContentDisposition { get; set; }
    /// <summary>Requests (after the one-byte probe) that may run at once; others get a 503.</summary>
    public int MaxConnections { get; set; } = int.MaxValue;
    /// <summary>Cuts each response after this many bytes.</summary>
    public int? DropAfter { get; set; }
    /// <summary>Pause after each 32 KB, to keep a download running while a test looks at it.</summary>
    public TimeSpan Delay { get; set; }
    /// <summary>Answers before the file is served; return true when the request was handled.</summary>
    public Func<HttpContext, Task<bool>>? Intercept { get; set; }

    public int PeakConnections { get; private set; }
    public long BytesSent;
    public ConcurrentQueue<(string Path, string? Range, string? Authorization)> Requests { get; } = new();
    public string Url { get; private set; } = string.Empty;

    public static async Task<FakeFileServer> StartAsync(int size = 0)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var server = new FakeFileServer(builder.Build());
        server.Content = RandomNumberGenerator.GetBytes(size);
        server._app.Run(server.HandleAsync);
        await server._app.StartAsync();
        server.Url = server._app.Urls.First();
        return server;
    }

    private async Task HandleAsync(HttpContext http)
    {
        Requests.Enqueue((http.Request.Path, http.Request.Headers.Range, http.Request.Headers.Authorization));
        if (Intercept is { } intercept && await intercept(http)) return;

        var content = Content;
        var (from, to) = (0L, content.Length - 1L);
        var headers = http.Response.Headers;
        headers.ETag = ETag;
        if (ContentDisposition is not null) headers.ContentDisposition = ContentDisposition;
        http.Response.ContentType = ContentType;
        var ifRange = http.Request.Headers.IfRange.ToString();
        if (Ranges && http.Request.GetTypedHeaders().Range?.Ranges.Single() is { } range && (ifRange.Length == 0 || ifRange == ETag))
        {
            (from, to) = (range.From ?? 0, Math.Min(range.To ?? to, to));
            if (from >= content.Length)
            {
                http.Response.StatusCode = 416;
                headers.ContentRange = $"bytes */{content.Length}";
                return;
            }

            http.Response.StatusCode = 206;
            headers.ContentRange = new ContentRangeHeaderValue(from, to, content.Length).ToString();
        }

        var probe = to == 0;
        var active = Interlocked.Increment(ref _active);
        try
        {
            if (!probe)
            {
                lock (Requests) PeakConnections = Math.Max(PeakConnections, Math.Min(active, MaxConnections));
                if (active > MaxConnections)
                {
                    headers.Clear();
                    http.Response.StatusCode = 503;
                    return;
                }
            }

            if (SendLength) http.Response.ContentLength = to - from + 1;
            var sent = 0;
            while (from <= to)
            {
                var count = (int)Math.Min(32 * 1024, to - from + 1);
                if (DropAfter is { } limit && sent + count > limit && !probe)
                {
                    await http.Response.Body.FlushAsync(http.RequestAborted);
                    http.Abort();
                    return;
                }

                await http.Response.Body.WriteAsync(content.AsMemory((int)from, count), http.RequestAborted);
                from += count;
                sent += count;
                if (!probe) Interlocked.Add(ref BytesSent, count);
                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, http.RequestAborted);
            }
        }
        catch (OperationCanceledException)
        {
            // The client closed the connection.
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
