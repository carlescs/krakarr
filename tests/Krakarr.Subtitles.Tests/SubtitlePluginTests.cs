using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Health;
using Krakarr.Data;
using Krakarr.Plugins;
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
    private KrakarrPaths Paths => new()
    {
        ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled"),
    };

    private string PluginsDirectory => Path.Combine(Paths.PluginsDirectory, "subtitles");

    private SubtitlePlugins Create()
    {
        Directory.CreateDirectory(PluginsDirectory);
        return new SubtitlePlugins(Paths, _services.GetRequiredService<IServiceScopeFactory>(), _services, NullLogger<SubtitlePlugins>.Instance);
    }

    private string PathOf(params string[] parts) => Path.Combine([PluginsDirectory, .. parts]);

    private void AddBundled(string id, string dll = SampleDll)
    {
        var path = Path.Combine(Paths.BundledPluginsDirectory, "subtitles", id + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, dll), path);
    }

    private string AddSample(string id, bool inFolder = false)
    {
        var path = inFolder ? PathOf(id, id + ".dll") : PathOf(id + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, SampleDll), path);
        return path;
    }

    private static bool InMemory(string id) => AssemblyLoadContext.All.Any(c => c.Name == PluginLoadContext.NameOf("subtitles", id));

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

        Assert.Equivalent(new PluginInfo(_prefix, PluginState.Loaded, "1.0.0", null, ["Sample plugin"]), Assert.Single(plugins.List()), strict: true);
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
        Assert.Equal(PluginState.Unloaded, Assert.Single(plugins.List()).State);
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
        var plugin = LoadedPlugin.Load(new PluginFile("subtitles", _prefix, file, false), typeof(ISubtitleProvider),
            (p, provider) => new PluginSubtitleProvider(p, (ISubtitleProvider)provider, NullLogger.Instance), [], new HashSet<string>(), _services, NullLogger.Instance);
        var unloading = false;
        AssemblyLoadContext.All.Single(c => c.Name == PluginLoadContext.NameOf("subtitles", _prefix)).Unloading += _ => unloading = true;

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
        var errors = plugins.List().Where(p => p.State == PluginState.Failed).ToDictionary(p => p.Id, p => p.Error);
        Assert.Equal("There is already a provider named 'sample'.", errors[_prefix + "-2"]);
        Assert.Equal("It isn't a .NET library.", errors["garbage"]);
        Assert.Equal("It has no class that implements ISubtitleProvider.", errors["other"]);
        Assert.Equal("Its folder has no empty.dll.", errors["empty"]);
        await AssertFreedAsync(_prefix + "-2");

        // Health names them once subtitles are on; the working one is checked like any provider.
        var health = new PluginHealthCheck([plugins], _settings);
        Assert.Empty(await health.CheckAsync(Ct));
        await _settings.SaveAsync(Settings, Ct);
        var problems = await health.CheckAsync(Ct);
        Assert.Equivalent(errors.Keys.Select(id => "subtitles." + id), problems.Select(p => p.Key), strict: true);
        Assert.All(problems, p => Assert.Equal("/settings/subtitles", p.Link));
        Assert.Empty(await new SubtitleHealthCheck(_settings, [], new HealthValidationCache(TimeProvider.System), TimeProvider.System, plugins).CheckAsync(Ct));
    }

    [Fact]
    public async Task A_plugin_cannot_take_the_name_of_a_built_in_provider()
    {
        _builtIn.Add(new BuiltIn("Sample"));
        using var plugins = Create();
        AddSample(_prefix);
        await plugins.ScanAsync(Ct);
        Assert.Equal(PluginState.Failed, Assert.Single(plugins.List()).State);
        Assert.Empty(plugins.Providers);
    }

    [Fact]
    public async Task An_added_plugin_replaces_the_bundled_one_of_the_same_name()
    {
        using var plugins = Create();
        AddBundled(_prefix);
        await plugins.ScanAsync(Ct);
        Assert.True(Assert.Single(plugins.List()).Bundled);

        var own = AddSample(_prefix);
        await plugins.ScanAsync(Ct);
        Assert.False(Assert.Single(plugins.List()).Bundled);
        Assert.Single(plugins.Providers);

        File.Delete(own);
        await plugins.ScanAsync(Ct);
        Assert.True(Assert.Single(plugins.List()).Bundled);
        Assert.Single(plugins.Providers);
    }

    [Fact]
    public async Task An_added_plugin_takes_over_a_bundled_provider_once_that_is_unloaded()
    {
        var (added, bundled) = (_prefix + "-a", _prefix + "-b"); // "a" would load first if bundled ones didn't
        using var plugins = Create();
        AddBundled(bundled);
        AddSample(added);
        await plugins.ScanAsync(Ct);
        Assert.Equal([(bundled, PluginState.Loaded), (added, PluginState.Failed)], plugins.List().Select(p => (p.Id, p.State)));

        await plugins.UnloadAsync(bundled, Ct);
        await plugins.LoadAsync(added, Ct);
        Assert.Equal([(bundled, PluginState.Unloaded), (added, PluginState.Loaded)], plugins.List().Select(p => (p.Id, p.State)));
    }

    /// <summary>Answers every request the same way, and notes that one was made.</summary>
    private sealed class FakeHttp(string body) : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) });
        }
    }

    private const string YifyPage = """
        <tr data-id="1"><td class="rating-cell"><span class="label">3</span></td><td><span class="sub-lang">English</span></td>
        <td><a href="/subtitles/movie-english-yify-1"><span class="text-muted">subtitle</span> Movie.2020</a></td><td class="other-cell"></td></tr>
        """;

    /// <summary>The providers Krakarr comes with, run as plugins: they answer under their stored name and leave nothing behind.</summary>
    [Theory]
    [InlineData("OpenSubtitles", "opensubtitles", """{"token":"t","data":[{"attributes":{"language":"en","files":[{"file_id":1}]}}]}""")]
    [InlineData("Subdl", "subdl", """{"status":true,"subtitles":[{"language":"EN","url":"/subtitle/1-2.zip"}]}""")]
    [InlineData("YifySubtitles", "yifysubtitles", YifyPage)]
    [InlineData("Subdivx", "subdivx", """{"items":[]}""")]
    [InlineData("Subtitulamos", "subtitulamos", """[{"show_id":1,"show_name":"Movie"}]""")]
    [InlineData("Gestdown", "gestdown", """{"shows":[{"id":"1","name":"Movie"}]}""")]
    public async Task Bundled_providers_are_freed_after_use(string plugin, string provider, string answer)
    {
        using var http = new FakeHttp(answer);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ISettingsService>(_settings);
        services.AddSingleton<IHttpClientFactory>(http);
        await using var provided = services.BuildServiceProvider();
        using var plugins = new SubtitlePlugins(Paths, provided.GetRequiredService<IServiceScopeFactory>(), provided, NullLogger<SubtitlePlugins>.Instance);
        AddBundled(_prefix, $"Krakarr.Subtitles.{plugin}.dll");
        await plugins.ScanAsync(Ct);
        Assert.Null(Assert.Single(plugins.List()).Error);

        await UseAsync(plugins, provider);
        Assert.True(http.Requests > 0);

        await plugins.UnloadAsync(_prefix, Ct);
        await AssertFreedAsync(_prefix);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task UseAsync(SubtitlePlugins plugins, string name)
    {
        var provider = Assert.Single(plugins.Providers);
        Assert.Equal(name, provider.Name);
        var settings = new SubtitleSettings { Providers = { [name] = new SubtitleProviderSettings { Enabled = true, ApiKey = "key", Username = "user", Password = Guid.NewGuid().ToString() } } };
        Assert.True(provider.IsConfigured(settings));
        foreach (var query in new[] { Query with { ImdbId = "tt0000001" }, Query with { MediaType = MediaType.Series, SeasonNumber = 1, EpisodeNumber = 1 } })
            await IgnoringAnswersAsync(async () => await provider.SearchAsync(query, settings, Ct));
        await IgnoringAnswersAsync(async () => await provider.DownloadAsync(new SubtitleCandidate { Provider = name, Payload = "1", Language = "en" }, settings, Ct));
        await IgnoringAnswersAsync(async () => await provider.TestAsync(settings, Ct));
    }

    /// <summary>The fake answers don't fit every request; how each provider reads them is tested elsewhere.</summary>
    private static async Task IgnoringAnswersAsync(Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (SubtitleProviderException)
        {
            // Expected for an answer that doesn't fit.
        }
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
