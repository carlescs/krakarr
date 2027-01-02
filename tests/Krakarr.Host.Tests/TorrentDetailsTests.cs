using System.Net;
using System.Reflection;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Downloads;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public sealed class TorrentDetailsTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string Key = Guid.NewGuid().ToString("N");

    /// <summary>An engine that only knows the details of one torrent, whose trackers have a passkey.</summary>
    public class DetailsEngine : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name == nameof(ITorrentEngine.GetDetailsAsync)
            ? Task.FromResult<TorrentDetails?>(new TorrentDetails
            {
                Status = new TorrentStatus { InfoHash = "aa", Name = "n", Category = "c", SavePath = "/d", State = DownloadState.Seeding },
                Client = "test",
                MagnetUri = $"magnet:?xt=urn:btih:{new string('a', 40)}&tr=https%3A%2F%2Ftracker.test%2F{Key}%2Fannounce",
                Trackers =
                [
                    new TorrentTrackerDetails { Url = $"https://tracker.test/{Key}/announce", Status = "Working" },
                    new TorrentTrackerDetails { Url = $"https://other.test/announce?passkey={Key}", Status = "Not working", Message = $"Unknown passkey {Key}" },
                ],
            })
            : throw new NotSupportedException(targetMethod?.Name);
    }

    [Fact]
    public async Task Details_never_show_a_passkey()
    {
        using var app = factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton(DispatchProxy.Create<ITorrentEngine, DetailsEngine>())));
        await factory.AdminClientAsync(Ct); // creates the account
        var client = app.CreateClient();
        using (var scope = app.Services.CreateScope())
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", (await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<GeneralSettings>(Ct)).ApiKey);
        }

        var response = await client.GetAsync("/api/v1/downloads/aa/details", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(Key, text);
        Assert.Contains("https://tracker.test/", text);
        Assert.Contains("https://other.test/", text);
    }
}
