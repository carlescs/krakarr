using System.Net;
using System.Runtime.CompilerServices;
using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Series.Tests;

/// <summary>The TheTVDB plugin as Krakarr loads it: it can be used and then freed.</summary>
public sealed class LoadedSeriesSourceTests() : LoadedPluginTests<SeriesSourcePlugins>("Krakarr.Series.Tvdb", SeriesSourceTools.HttpClientName)
{
    private readonly SeriesSourceConnection _source = new(Values.Of(("apiKey", Guid.NewGuid().ToString("N"))), "es-ES");

    private sealed class Tvdb : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/v4/login" => """{"data":{"token":"tok"}}""",
                "/v4/search" => """{"data":[{"tvdb_id":"81189","name":"Breaking Bad"},{"tvdb_id":"-1","name":"Nothing"}]}""",
                "/v4/series/81189/extended" => """{"data":{"id":81189,"name":"Breaking Bad","aliases":[{"language":"spa","name":"Metástasis"}]}}""",
                "/v4/series/81189/episodes/default/spa" => """{"data":{"episodes":[{"id":1,"seasonNumber":1,"number":1},{"id":2,"seasonNumber":1,"number":1}]}}""",
                _ => null,
            };
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    protected override void AddModule(IServiceCollection services) => services.AddKrakarrSeries();

    protected override HttpMessageHandler Service() => new Tvdb();

    [Fact]
    public async Task A_source_kept_after_unloading_says_so()
    {
        var source = Assert.Single(Plugins.Providers);
        Assert.True(await Plugins.UnloadAsync(Plugin, Ct));
        var failure = await Assert.ThrowsAsync<MetadataException>(() => source.GetSeriesAsync(_source, 81189, Ct));
        Assert.Equal("TheTVDB was unloaded", failure.Message);
    }

    [Fact]
    public async Task Its_health_only_matters_while_another_source_than_tmdb_is_selected()
    {
        Assert.Equal((false, true), await InUseAsync(Values.FromTvdb()));
        Assert.Equal(("series metadata", "/settings/metadata"), (Plugins.Label, Plugins.SettingsLink));
    }

    /// <summary>Calls everything a source can do, and returns what it found.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    protected override async Task<object> UseAsync()
    {
        var source = Assert.Single(Plugins.Providers);
        var directory = Services.GetRequiredService<SeriesSourceDirectory>();
        Assert.Equal("TheTVDB needs: API key", directory.SetupProblem(source, []));
        Assert.Null(directory.SetupProblem(source, _source.Settings));
        await source.TestAsync(_source, Ct);
        var results = await source.SearchAsync(_source, "breaking", Ct);
        Assert.Equal(81189, Assert.Single(results).TvdbId);
        var info = await source.GetSeriesAsync(_source, 81189, Ct);
        Assert.Equal(1, Assert.Single(info.Episodes).TvdbId); // the same episode twice counts once
        Assert.Contains(info.AlternateTitles, t => t is { Title: "Metástasis", Language: "es" });
        return (results, info);
    }
}
