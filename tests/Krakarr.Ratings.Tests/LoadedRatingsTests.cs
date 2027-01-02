using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;
using Krakarr.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Ratings.Tests;

/// <summary>The OMDb plugin as Krakarr loads it: it can be used and then freed.</summary>
public sealed class LoadedRatingsTests() : LoadedPluginTests<RatingsPlugins>("Krakarr.Ratings.Omdb", RatingsModule.HttpClientName)
{
    private readonly PluginValues _settings = new([KeyValuePair.Create("apiKey", JsonSerializer.SerializeToElement(Guid.NewGuid().ToString("N")))]);

    private sealed class Omdb : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            string Id(string id) => $"i={id}&";
            var (status, body) = query switch
            {
                _ when query.Contains(Id("tt0000001")) => (HttpStatusCode.OK, """{"Response":"True","imdbRating":"8.7","imdbVotes":"1,234","Metascore":"N/A","Rated":"Not Rated","Ratings":[{"Source":"Rotten Tomatoes","Value":"83%"},{"Source":"Metacritic","Value":"73/100"}],"tomatoURL":"https://tomatoes.example.com/m/x"}"""),
                _ when query.Contains(Id("tt0000002")) => (HttpStatusCode.OK, """{"Response":"False","Error":"Movie not found!"}"""),
                _ when query.Contains(Id("tt0000003")) => (HttpStatusCode.OK, """{"Response":"False","Error":"Request limit reached!"}"""),
                _ when query.Contains(Id("tt0000004")) => (HttpStatusCode.Unauthorized, "{}"),
                _ when query.Contains(Id("tt0000005")) => (HttpStatusCode.OK, """{"Response":"False","Error":"Something odd"}"""),
                _ when query.Contains(Id("tt0000006")) => (HttpStatusCode.OK, "<html>"),
                _ when query.Contains(Id("tt0000007")) => throw new HttpRequestException("Name or service not known"),
                _ => (HttpStatusCode.BadGateway, ""),
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    protected override void AddModule(IServiceCollection services) => services.AddKrakarrRatings();

    protected override HttpMessageHandler Service() => new Omdb();

    [Theory]
    [InlineData("tt0000002", RatingsOutcome.NotFound)]
    [InlineData("tt0000003", RatingsOutcome.Refused)]
    [InlineData("tt0000004", RatingsOutcome.Refused)]
    public async Task Unknown_titles_and_a_used_up_quota_are_told_apart(string imdbId, RatingsOutcome expected) =>
        Assert.Equal(new RatingsLookup(expected), await Assert.Single(Plugins.Providers).LookupAsync(_settings, imdbId, Ct));

    [Theory]
    [InlineData("tt0000005", "Something odd")]
    [InlineData("tt0000006", "can't be read")]
    [InlineData("tt0000007", "can't be read")]
    [InlineData("tt0000008", "HTTP 502")]
    public async Task Anything_else_is_a_failure(string imdbId, string expected)
    {
        var failure = await Assert.ThrowsAsync<MetadataException>(() => Assert.Single(Plugins.Providers).LookupAsync(_settings, imdbId, Ct));
        Assert.Contains(expected, failure.Message);
    }

    [Fact]
    public async Task Its_health_only_matters_while_ratings_are_on() =>
        Assert.Equal((false, true), await InUseAsync(new MetadataSettings { RatingsProvider = "omdb" }));

    [MethodImpl(MethodImplOptions.NoInlining)]
    protected override async Task<object> UseAsync()
    {
        var provider = Assert.Single(Plugins.Providers);
        var directory = Services.GetRequiredService<RatingsDirectory>();
        Assert.Equal("OMDb needs: API key", directory.SetupProblem(provider, []));
        Assert.Null(directory.SetupProblem(provider, _settings));
        var found = await provider.LookupAsync(_settings, "tt0000001", Ct);
        Assert.Equal(new RatingsLookup(RatingsOutcome.Found, new RatingsInfo(8.7, 1234, 83, 73, null)), found);
        return found.Info!;
    }
}
