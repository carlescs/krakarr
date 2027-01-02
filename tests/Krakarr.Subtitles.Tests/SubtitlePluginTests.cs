using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Health;
using Krakarr.Data;
using Krakarr.Subtitles.Plugins;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Subtitles.Tests;

public sealed class SubtitlePluginTests : IDisposable
{
    private const string SampleDll = "Krakarr.Subtitles.SamplePlugin.dll";

    private static readonly SubtitleQuery Query = new() { MediaType = MediaType.Movie, Title = "Movie", Year = 2020, Languages = ["en", "es"] };

    private static readonly SubtitleSettings Settings = new()
    {
        Enabled = true,
        Providers = { ["sample"] = new SubtitleProviderSettings { Enabled = true, ApiKey = "key" } },
    };

    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-plugins").FullName;
    private readonly string _prefix = "p" + Guid.NewGuid().ToString("N"); // plugin contexts are looked up process-wide
    private readonly MemorySettings _settings = new();
    private readonly List<ISubtitleProvider> _builtIn = [];
    private readonly ServiceProvider _services;

    private sealed class MemorySettings : ISettingsService
    {
        private readonly Dictionary<Type, object> _values = [];
        public Task<T> GetAsync<T>(CancellationToken ct = default) where T : class, ISettingsSection, new() =>
            Task.FromResult(_values.TryGetValue(typeof(T), out var v) ? (T)v : new T());
        public Task SaveAsync<T>(T value, CancellationToken ct = default) where T : class, ISettingsSection, new()
        {
            _values[typeof(T)] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class BuiltIn(string name) : ISubtitleProvider
    {
        public string Name => name;
        public bool IsConfigured(SubtitleSettings settings) => true;
        public Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> TestAsync(SubtitleSettings settings, CancellationToken ct = default) => Task.FromResult("ok");
    }

    public SubtitlePluginTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ISettingsService>(_settings);
        services.AddTransient<IEnumerable<ISubtitleProvider>>(_ => _builtIn);
        _services = services.BuildServiceProvider();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private KrakarrPaths Paths => new() { ConfigDirectory = _config, DefaultDownloadDirectory = _config };

    private SubtitlePlugins Create()
    {
        Directory.CreateDirectory(Paths.SubtitlePluginsDirectory);
        return new SubtitlePlugins(Paths, _services.GetRequiredService<IServiceScopeFactory>(), _services, NullLogger<SubtitlePlugins>.Instance);
    }

    private string PathOf(params string[] parts) => Path.Combine([Paths.SubtitlePluginsDirectory, .. parts]);

    private string AddSample(string id, bool inFolder = false)
    {
        var path = inFolder ? PathOf(id, id + ".dll") : PathOf(id + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, SampleDll), path);
        return path;
    }

    private static bool InMemory(string id) => AssemblyLoadContext.All.Any(c => c.Name == PluginLoadContext.NamePrefix + id);

    private static async Task AssertFreedAsync(string id)
    {
        for (var i = 0; i < 50 && InMemory(id); i++)
        {
            GC.GetTotalMemory(forceFullCollection: true); // unloading ends with a collection, which may not come by itself here
            await Task.Delay(10, Ct);
        }

        Assert.False(InMemory(id), "the plugin is still in memory");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Finds_a_dll_and_uses_its_provider(bool inFolder)
    {
        using var plugins = Create();
        AddSample(_prefix, inFolder);

        await plugins.ScanAsync(Ct);

        Assert.Equivalent(new SubtitlePluginInfo(_prefix, SubtitlePluginState.Loaded, "1.0.0", null, ["Sample plugin"]), Assert.Single(plugins.List()), strict: true);
        var provider = Assert.Single(plugins.Providers);
        Assert.False(provider.IsConfigured(new SubtitleSettings()));
        Assert.True(provider.IsConfigured(Settings));
        var found = await provider.SearchAsync(Query, Settings, Ct);
        Assert.Equal(["en", "es"], found.Select(c => c.Language));
        Assert.All(found, c => Assert.Equal("sample", c.Provider));
        Assert.Contains("Movie/en", System.Text.Encoding.UTF8.GetString((await provider.DownloadAsync(found[0], Settings, Ct)).Data));
        Assert.Equal("The sample plugin works", await provider.TestAsync(Settings, Ct));
        await Assert.ThrowsAsync<SubtitleProviderException>(() => provider.TestAsync(new SubtitleSettings(), Ct));
    }

    [Fact]
    public async Task Unloading_frees_the_plugin_and_lasts_until_it_is_loaded_again()
    {
        using var plugins = Create();
        AddSample(_prefix);
        await plugins.ScanAsync(Ct);
        Assert.True(InMemory(_prefix));
        await AssertSearchesAsync(plugins);

        Assert.True(await plugins.UnloadAsync(_prefix, Ct));
        Assert.Empty(plugins.Providers);
        await AssertFreedAsync(_prefix);

        // Neither a scan nor a restart brings it back.
        await plugins.ScanAsync(Ct);
        Assert.Equal(SubtitlePluginState.Unloaded, Assert.Single(plugins.List()).State);
        using (var restarted = Create())
        {
            await restarted.ScanAsync(Ct);
            Assert.Empty(restarted.Providers);
        }

        Assert.True(await plugins.LoadAsync(_prefix, Ct));
        await AssertSearchesAsync(plugins);
    }

    /// <summary>On its own, so no local of the test keeps the plugin alive.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task AssertSearchesAsync(SubtitlePlugins plugins) =>
        Assert.NotEmpty(await Assert.Single(plugins.Providers).SearchAsync(Query, Settings, Ct));

    [Fact]
    public async Task A_provider_still_held_after_unloading_says_so()
    {
        using var plugins = Create();
        AddSample(_prefix);
        await plugins.ScanAsync(Ct);
        var provider = plugins.Providers[0];

        await plugins.UnloadAsync(_prefix, Ct);

        Assert.False(provider.IsConfigured(Settings));
        var ex = await Assert.ThrowsAsync<SubtitleProviderException>(() => provider.SearchAsync(Query, Settings, Ct));
        Assert.Equal("Sample plugin was unloaded", ex.Message);
    }

    [Fact]
    public void A_running_call_ends_before_the_plugin_is_released()
    {
        var file = AddSample(_prefix);
        var plugin = LoadedPlugin.Load(_prefix, file, new HashSet<string>(), _services, NullLogger.Instance);
        var unloading = false;
        AssemblyLoadContext.All.Single(c => c.Name == PluginLoadContext.NamePrefix + _prefix).Unloading += _ => unloading = true;

        Assert.True(plugin.TryEnter());
        plugin.Retire();
        Assert.False(plugin.TryEnter());
        Assert.False(unloading);
        plugin.Exit();
        Assert.True(unloading);
    }

    [Fact]
    public async Task A_scan_reloads_changed_files_keeps_the_rest_and_drops_deleted_ones()
    {
        using var plugins = Create();
        var file = AddSample(_prefix);
        await plugins.ScanAsync(Ct);
        var first = plugins.Providers[0];

        await plugins.ScanAsync(Ct);
        Assert.Same(first, plugins.Providers[0]);

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        await plugins.ScanAsync(Ct);
        Assert.NotSame(first, Assert.Single(plugins.Providers));

        File.Delete(file);
        await plugins.ScanAsync(Ct);
        Assert.Empty(plugins.List());
        Assert.Empty(plugins.Providers);
    }

    [Fact]
    public async Task Broken_plugins_are_reported_and_do_not_affect_the_others()
    {
        using var plugins = Create();
        AddSample(_prefix + "-1");
        AddSample(_prefix + "-2"); // the same provider again
        await File.WriteAllTextAsync(PathOf("garbage.dll"), "not a library", Ct);
        File.Copy(typeof(KrakarrPaths).Assembly.Location, PathOf("other.dll"));
        Directory.CreateDirectory(PathOf("empty"));

        await plugins.ScanAsync(Ct);

        Assert.Single(plugins.Providers);
        var errors = plugins.List().Where(p => p.State == SubtitlePluginState.Failed).ToDictionary(p => p.Id, p => p.Error);
        Assert.Equal("There is already a provider named 'sample'.", errors[_prefix + "-2"]);
        Assert.Equal("It isn't a .NET library.", errors["garbage"]);
        Assert.Equal("It has no class that implements ISubtitleProvider.", errors["other"]);
        Assert.Equal("Its folder has no empty.dll.", errors["empty"]);
        await AssertFreedAsync(_prefix + "-2");

        // Health names them; the working one is checked like any provider.
        await _settings.SaveAsync(Settings, Ct);
        var problems = await new SubtitleHealthCheck(_settings, [], new HealthValidationCache(TimeProvider.System), TimeProvider.System, plugins).CheckAsync(Ct);
        Assert.Equivalent(errors.Keys.Select(id => "plugin." + id), problems.Select(p => p.Key), strict: true);
    }

    [Fact]
    public async Task A_plugin_cannot_take_the_name_of_a_built_in_provider()
    {
        _builtIn.Add(new BuiltIn("Sample"));
        using var plugins = Create();
        AddSample(_prefix);
        await plugins.ScanAsync(Ct);
        Assert.Equal(SubtitlePluginState.Failed, Assert.Single(plugins.List()).State);
        Assert.Empty(plugins.Providers);
    }

    [Fact]
    public async Task Ids_that_are_not_in_the_folder_are_unknown()
    {
        using var plugins = Create();
        Assert.False(await plugins.LoadAsync("../" + _prefix, Ct));
        Assert.False(await plugins.UnloadAsync(_prefix, Ct));
        Assert.Empty((await _settings.GetAsync<SubtitlePluginSettings>(Ct)).Unloaded);
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_config, recursive: true);
    }
}
