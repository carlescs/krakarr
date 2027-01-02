using System.Net;
using System.Runtime.CompilerServices;
using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Series.Tests;

/// <summary>The TheXEM plugin as Krakarr loads it: it can be used and then freed.</summary>
public sealed class LoadedSceneMappingTests() : LoadedPluginTests<SceneMappingPlugins>("Krakarr.SceneMapping.TheXem", SceneMappingHttp.ClientName)
{
    private sealed class Xem : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = request.RequestUri!.PathAndQuery switch
            {
                "/map/all?id=7&origin=tvdb" => (HttpStatusCode.OK, """{"result":"success","data":[{"scene":{"season":1,"episode":13},"tvdb":{"season":2,"episode":1}}]}"""),
                "/map/names?id=7&origin=tvdb" => (HttpStatusCode.OK, """{"result":"success","data":{"all":["Scene Show"]}}"""),
                "/map/names?id=8&origin=tvdb" => (HttpStatusCode.OK, """{"result":"failure","message":"no show with the tvdb_id 8 found"}"""),
                "/map/names?id=9&origin=tvdb" => (HttpStatusCode.OK, "<html>"),
                "/map/names?id=10&origin=tvdb" => throw new HttpRequestException("Name or service not known"),
                _ => (HttpStatusCode.BadGateway, ""),
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    protected override void AddModule(IServiceCollection services) => services.AddKrakarrSeries();

    protected override HttpMessageHandler Service() => new Xem();

    [Theory]
    [InlineData(9, "invalid response")]
    [InlineData(10, "Cannot reach TheXEM")]
    [InlineData(11, "HTTP 502")]
    public async Task Failures_are_told_apart_from_series_without_a_mapping(int tvdbId, string expected)
    {
        var provider = Assert.Single(Plugins.Providers);
        Assert.Empty(await provider.GetNamesAsync([], 8, Ct));
        Assert.Contains(expected, (await Assert.ThrowsAsync<MetadataException>(() => provider.GetNamesAsync([], tvdbId, Ct))).Message);
    }

    [Fact]
    public async Task Its_health_only_matters_while_scene_mapping_is_on() =>
        Assert.Equal((false, true), await InUseAsync(new MetadataSettings { SceneMappingProvider = "thexem" }));

    [MethodImpl(MethodImplOptions.NoInlining)]
    protected override async Task<object> UseAsync()
    {
        var provider = Assert.Single(Plugins.Providers);
        Assert.Null(Services.GetRequiredService<SceneMappingDirectory>().SetupProblem(provider, []));
        var mappings = await provider.GetMappingsAsync([], 7, Ct);
        Assert.Equal([new Series.SceneMapping(2, 1, 1, 13)], mappings);
        var names = await provider.GetNamesAsync([], 7, Ct);
        Assert.Equal(["Scene Show"], names);
        return (mappings, names);
    }
}
