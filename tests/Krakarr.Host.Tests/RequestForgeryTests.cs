using System.Net;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Krakarr.Host.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Changes made with a session cookie need the app's header, which another site's form can't send.</summary>
public sealed class RequestForgeryTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private const string BodylessPost = "/api/v1/auth/sessions/revoke";

    [Fact]
    public async Task Cookie_requests_that_change_something_need_the_header()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        Assert.True((await client.PostAsync(BodylessPost, null, ct)).IsSuccessStatusCode);

        client.DefaultRequestHeaders.Remove(RequestForgery.Header);
        var refused = await client.PostAsync(BodylessPost, null, ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains(RequestForgery.Header, await refused.Content.ReadAsStringAsync(ct));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/v1/indexers/1", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/movies", ct)).StatusCode);
    }

    [Fact]
    public async Task The_api_key_works_without_the_header()
    {
        var ct = TestContext.Current.CancellationToken;
        await factory.AdminClientAsync(ct);
        using var scope = factory.Services.CreateScope();
        var key = (await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<GeneralSettings>(ct)).ApiKey;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove(RequestForgery.Header);
        client.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeader, key);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/api/v1/indexers/999", ct)).StatusCode);
    }
}
