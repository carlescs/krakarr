using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Krakarr.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Tests.Shared;

/// <summary>
/// One of the plugins Krakarr comes with, as Krakarr loads it: it can be used and then freed. Compiled into the test projects that
/// need it, which copy the plugins they build to <c>plugins-to-load</c>.
/// </summary>
/// <typeparam name="THost">The host of the plugin's kind.</typeparam>
/// <param name="plugin">The plugin's project.</param>
/// <param name="httpClient">Name of the HTTP client the plugin asks for.</param>
public abstract class LoadedPluginTests<THost>(string plugin, string httpClient) : IAsyncLifetime where THost : class, IPluginHost
{
    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-plugin").FullName;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected ServiceProvider Services { get; private set; } = null!;

    protected THost Plugins => Services.GetRequiredService<THost>();

    protected string Plugin => plugin;

    /// <summary>Adds the module of the plugin's kind.</summary>
    protected abstract void AddModule(IServiceCollection services);

    /// <summary>The service the plugin talks to.</summary>
    protected abstract HttpMessageHandler Service();

    /// <summary>Calls everything the provider can do, and returns what it answered. Must not be inlined, or the provider stays in use.</summary>
    protected abstract Task<object> UseAsync();

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        AddModule(services);
        services.AddSingleton(new KrakarrPaths { ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled") });
        services.AddHttpClient(httpClient).ConfigurePrimaryHttpMessageHandler(Service);
        Services = services.BuildServiceProvider();
        await using var scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync(Ct);

        var bundled = Directory.CreateDirectory(Path.Combine(_config, "bundled", Plugins.Kind)).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "plugins-to-load", $"{plugin}.plugin"), Path.Combine(bundled, $"{plugin}.dll"));
        await Plugins.ScanAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        await _connection.DisposeAsync();
        Directory.Delete(_config, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task An_unloaded_plugin_leaves_memory_and_can_be_loaded_again()
    {
        var used = await UseAsync();
        var context = new WeakReference(PluginContext());

        Assert.True(await Plugins.UnloadAsync(plugin, Ct));
        for (var i = 0; i < 50 && context.IsAlive; i++)
        {
            GC.GetTotalMemory(forceFullCollection: true);
            await Task.Delay(10, Ct);
        }

        Assert.False(context.IsAlive, "the plugin is still in memory");
        Assert.NotNull(used); // what it returned outlives it
        Assert.True(await Plugins.LoadAsync(plugin, Ct));
        Assert.Equal(PluginState.Loaded, Assert.Single(Plugins.List()).State);
    }

    /// <summary>Whether the plugins are in use by default, and with these settings.</summary>
    protected async Task<(bool Before, bool After)> InUseAsync(MetadataSettings with)
    {
        await using var scope = Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        var before = await Plugins.InUseAsync(settings, Ct);
        await settings.SaveAsync(with, Ct);
        return (before, await Plugins.InUseAsync(settings, Ct));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private AssemblyLoadContext PluginContext() => AssemblyLoadContext.All.Single(c => c.Name == $"plugin:{Plugins.Kind}:{plugin}");
}
