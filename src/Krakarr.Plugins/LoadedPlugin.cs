using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Plugins;

/// <summary>The plugin can't be used; the message says why.</summary>
public sealed class PluginLoadException(string message) : Exception(message);

/// <param name="Id">Name of the plugin's folder, or of its DLL without the extension.</param>
internal sealed record PluginFile(string Kind, string Id, string Path, bool Bundled);

/// <summary>
/// A plugin in memory. It is let go once it is retired and the last call into it has returned, so unloading never pulls
/// the code from under a running search.
/// </summary>
public sealed partial class LoadedPlugin
{
    private readonly Lock _lock = new();
    private readonly PluginLoadContext _context;
    private readonly ILogger _logger;
    private readonly List<object> _instances = [];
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
    public IReadOnlyList<PluginProxy> Providers { get; private set; } = [];

    /// <summary>At most 32 characters (providers are stored by name), and safe as a key in settings and URLs.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderName();

    /// <summary>Loads the plugin and creates its providers; anything that goes wrong is thrown, with nothing left loaded.</summary>
    /// <param name="contract">What a class has to implement to be one of its providers.</param>
    /// <param name="wrap">Puts a provider behind the proxy the rest of Krakarr sees; may refuse it with a <see cref="PluginLoadException"/>.</param>
    /// <param name="reservedNames">Names a provider may not have; <paramref name="takenNames"/> are those of others.</param>
    internal static LoadedPlugin Load(PluginFile file, Type contract, Func<LoadedPlugin, object, PluginProxy> wrap,
        IReadOnlyCollection<string> reservedNames, IReadOnlySet<string> takenNames, IServiceProvider services, ILogger logger)
    {
        var plugin = new LoadedPlugin(file.Id, file.Bundled, new PluginLoadContext(file.Kind, file.Id, file.Path), logger);
        try
        {
            plugin.CreateProviders(contract, wrap, reservedNames, takenNames, new PluginServices(services));
            return plugin;
        }
        catch
        {
            plugin.Retire();
            throw;
        }
    }

    private void CreateProviders(Type contract, Func<LoadedPlugin, object, PluginProxy> wrap, IReadOnlyCollection<string> reservedNames,
        IReadOnlySet<string> takenNames, PluginServices services)
    {
        var assembly = _context.LoadMain();
        Version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString();

        var types = assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false } && t.IsAssignableTo(contract)).ToList();
        if (types.Count == 0) throw new PluginLoadException($"It has no class that implements {contract.Name}.");

        var names = new HashSet<string>(takenNames, StringComparer.OrdinalIgnoreCase);
        var providers = new List<PluginProxy>();
        foreach (var type in types)
        {
            var instance = ActivatorUtilities.CreateInstance(services, type);
            _instances.Add(instance);
            var provider = wrap(this, instance);
            if (provider.Name is null || !ProviderName().IsMatch(provider.Name) || reservedNames.Contains(provider.Name))
                throw new PluginLoadException($"The provider name '{provider.Name}' can't be used: take up to 32 lowercase letters, digits, '-' and '_'.");
            if (!names.Add(provider.Name)) throw new PluginLoadException($"There is already a provider named '{provider.Name}'.");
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
    internal void Retire()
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
                _logger.LogWarning("Plugin {Plugin} failed to clean up: {Message}", Id, ex.Message);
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
