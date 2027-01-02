using System.Reflection;
using System.Text.RegularExpressions;
using Krakarr.Core.Configuration;
using Krakarr.Core.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Subtitles.Plugins;

/// <summary>The plugin can't be used; the message says why.</summary>
public sealed class PluginLoadException(string message) : Exception(message);

/// <summary>
/// A plugin in memory. It is let go once it is retired and the last call into it has returned, so unloading never pulls
/// the code from under a running search.
/// </summary>
internal sealed partial class LoadedPlugin
{
    /// <summary>The settings a provider can have (<see cref="SubtitleProviderSettings"/>), as the settings page names them.</summary>
    private static readonly string[] FieldKeys = ["apiKey", "username", "password"];

    /// <summary>Stored as the provider of subtitles that came from no provider.</summary>
    private static readonly string[] ReservedNames = [SubtitleUpgrade.DiskProvider, SubtitleEndpoints.EmbeddedProvider];

    private readonly Lock _lock = new();
    private readonly PluginLoadContext _context;
    private readonly ILogger _logger;
    private readonly List<ISubtitleProvider> _instances = [];
    private int _calls;
    private bool _retired;

    private LoadedPlugin(string id, bool bundled, PluginLoadContext context, ILogger logger)
    {
        Id = id;
        Bundled = bundled;
        _context = context;
        _logger = logger;
    }

    public string Id { get; }
    public bool Bundled { get; }
    public string? Version { get; private set; }
    public IReadOnlyList<PluginSubtitleProvider> Providers { get; private set; } = [];

    /// <summary>At most 32 characters (the column it is stored in), and safe as a key in settings and URLs.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderName();

    /// <summary>Loads the plugin and creates its providers; anything that goes wrong is thrown, with nothing left loaded.</summary>
    public static LoadedPlugin Load(string id, string file, bool bundled, IReadOnlySet<string> takenNames, IServiceProvider services, ILogger logger)
    {
        var plugin = new LoadedPlugin(id, bundled, new PluginLoadContext(id, file), logger);
        try
        {
            plugin.CreateProviders(takenNames, new PluginServices(services));
            return plugin;
        }
        catch
        {
            plugin.Retire();
            throw;
        }
    }

    private void CreateProviders(IReadOnlySet<string> takenNames, PluginServices services)
    {
        var assembly = _context.LoadMain();
        Version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString();

        var types = assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false } && t.IsAssignableTo(typeof(ISubtitleProvider))).ToList();
        if (types.Count == 0) throw new PluginLoadException($"It has no class that implements {nameof(ISubtitleProvider)}.");

        var names = new HashSet<string>(takenNames, StringComparer.OrdinalIgnoreCase);
        var providers = new List<PluginSubtitleProvider>();
        foreach (var type in types)
        {
            var instance = (ISubtitleProvider)ActivatorUtilities.CreateInstance(services, type);
            _instances.Add(instance);
            var provider = new PluginSubtitleProvider(this, instance, _logger);
            if (provider.Name is null || !ProviderName().IsMatch(provider.Name) || ReservedNames.Contains(provider.Name))
                throw new PluginLoadException($"The provider name '{provider.Name}' can't be used: take up to 32 lowercase letters, digits, '-' and '_'.");
            if (!names.Add(provider.Name)) throw new PluginLoadException($"There is already a provider named '{provider.Name}'.");
            if (provider.Descriptor.Fields?.FirstOrDefault(f => !FieldKeys.Contains(f.Key)) is { } unknown)
                throw new PluginLoadException($"The provider '{provider.Name}' asks for a setting '{unknown.Key}'; only {string.Join(", ", FieldKeys)} can be stored.");
            providers.Add(provider);
        }

        Providers = providers;
    }

    /// <summary>Call before running plugin code; false when it is being unloaded. Pair with <see cref="Exit"/>.</summary>
    public bool TryEnter()
    {
        lock (_lock)
        {
            if (_retired) return false;
            _calls++;
            return true;
        }
    }

    public void Exit()
    {
        lock (_lock)
        {
            _calls--;
            if (!_retired || _calls > 0) return;
        }

        Release();
    }

    /// <summary>Refuses new calls and unloads the plugin: now, or when the last running call returns.</summary>
    public void Retire()
    {
        lock (_lock)
        {
            if (_retired) return;
            _retired = true;
            if (_calls > 0) return;
        }

        Release();
    }

    private void Release()
    {
        foreach (var instance in _instances.OfType<IDisposable>())
        {
            try
            {
                instance.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Subtitle plugin {Plugin} failed to clean up: {Message}", Id, ex.Message);
            }
        }

        _instances.Clear();
        _context.Unload(); // the garbage collector frees the memory once nothing refers to the plugin
    }

    /// <summary>
    /// What a provider's constructor may ask for. Resolving from the application's container instead would leave the plugin's
    /// types in its caches, and the plugin could never be freed.
    /// </summary>
    private sealed class PluginServices(IServiceProvider services) : IServiceProvider
    {
        private static readonly Type[] Available = [typeof(IHttpClientFactory), typeof(IConfiguration), typeof(ILoggerFactory), typeof(TimeProvider)];

        public object? GetService(Type serviceType)
        {
            if (Available.Contains(serviceType)) return services.GetService(serviceType);
            return serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>)
                ? Activator.CreateInstance(typeof(Logger<>).MakeGenericType(serviceType.GenericTypeArguments), services.GetRequiredService<ILoggerFactory>())
                : null;
        }
    }
}

/// <summary>
/// Stands between Krakarr and a plugin's provider: whatever the plugin throws comes out as a
/// <see cref="SubtitleProviderException"/>, and after unloading it only says so.
/// </summary>
internal sealed class PluginSubtitleProvider : ISubtitleProvider
{
    private readonly LoadedPlugin _plugin;
    private readonly ISubtitleProvider _inner;
    private readonly ILogger _logger;

    public PluginSubtitleProvider(LoadedPlugin plugin, ISubtitleProvider inner, ILogger logger)
    {
        _plugin = plugin;
        _inner = inner;
        _logger = logger;
        Name = inner.Name;
        DisplayName = string.IsNullOrWhiteSpace(inner.DisplayName) ? Name : inner.DisplayName;
        // Copied, so the plugin can't change it after it was checked.
        var descriptor = inner.Descriptor;
        Descriptor = descriptor with { Fields = descriptor.Fields?.ToList() };
    }

    public string PluginId => _plugin.Id;
    public bool Bundled => _plugin.Bundled;
    public string Name { get; }
    public string DisplayName { get; }
    public SubtitleProviderDescriptor Descriptor { get; }

    public DateTimeOffset? BackoffUntil => Ask(() => _inner.BackoffUntil, "backoff");

    public bool IsConfigured(SubtitleSettings settings) => Ask(() => _inner.IsConfigured(settings), "configuration check");

    public Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default) =>
        CallAsync<IReadOnlyList<SubtitleCandidate>>(async () =>
            // Downloads find the provider by this name, so it isn't left to the plugin.
            [.. (await _inner.SearchAsync(query, settings, ct)).Select(c => c with { Provider = Name, ReleaseNames = [.. c.ReleaseNames] })], ct);

    public Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default) =>
        CallAsync(() => _inner.DownloadAsync(candidate, settings, ct), ct);

    public Task<string> TestAsync(SubtitleSettings settings, CancellationToken ct = default) =>
        CallAsync(() => _inner.TestAsync(settings, ct), ct);

    private async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        if (!_plugin.TryEnter()) throw new SubtitleProviderException($"{DisplayName} was unloaded");
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not SubtitleProviderException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Subtitle plugin {Plugin} failed", PluginId);
            throw new SubtitleProviderException($"{DisplayName} failed: {PublicError.Describe(ex)}");
        }
        finally
        {
            _plugin.Exit();
        }
    }

    private T? Ask<T>(Func<T> question, string what)
    {
        if (!_plugin.TryEnter()) return default;
        try
        {
            return question();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Subtitle plugin {Plugin} failed its {What}: {Message}", PluginId, what, ex.Message);
            return default;
        }
        finally
        {
            _plugin.Exit();
        }
    }
}
