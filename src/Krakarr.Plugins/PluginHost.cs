using System.Reflection;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Plugins;

public enum PluginState
{
    Loaded,
    /// <summary>Unloaded by an admin; it stays that way after a restart.</summary>
    Unloaded,
    Failed,
}

/// <param name="Id">Name of the plugin's folder, or of its DLL without the extension.</param>
/// <param name="Error">Why it isn't loaded, when <paramref name="State"/> is <see cref="PluginState.Failed"/>.</param>
/// <param name="Providers">Display names of the providers it added.</param>
/// <param name="Bundled">Comes with Krakarr, rather than from the plugins folder.</param>
public sealed record PluginInfo(string Id, PluginState State, string? Version, string? Error, IReadOnlyList<string> Providers, bool Bundled = false);

/// <summary>A kind's plugins that an admin unloaded, by id.</summary>
public interface IPluginSettings : ISettingsSection
{
    List<string> Unloaded { get; init; }
}

/// <summary>The plugins of one kind, whatever they provide: for the API, the health check and startup.</summary>
public interface IPluginHost
{
    /// <summary>Names the kind in URLs, and its folder below <see cref="KrakarrPaths.PluginsDirectory"/>.</summary>
    string Kind { get; }
    /// <summary>The kind in a sentence: "The {Label} plugin …".</summary>
    string Label { get; }
    /// <summary>Settings page that lists the plugins.</summary>
    string SettingsLink { get; }
    /// <summary>The folder on the server plugins are put in.</summary>
    string PluginsDirectory { get; }

    IReadOnlyList<PluginInfo> List();

    /// <summary>
    /// Loads plugins that are new, whose files changed or that failed before, and drops those whose files are gone.
    /// Plugins an admin unloaded stay unloaded.
    /// </summary>
    Task ScanAsync(CancellationToken ct = default);

    /// <summary>Loads a plugin that was unloaded; false when there is none with this id.</summary>
    Task<bool> LoadAsync(string id, CancellationToken ct = default);

    /// <summary>Takes a plugin's providers away and frees it once its running calls end; false when there is none with this id.</summary>
    Task<bool> UnloadAsync(string id, CancellationToken ct = default);

    /// <summary>False while the feature the plugins are for is off, so that health doesn't complain about them.</summary>
    Task<bool> InUseAsync(ISettingsService settings, CancellationToken ct = default);
}

/// <summary>
/// Providers of one kind from DLLs: those Krakarr comes with (<see cref="KrakarrPaths.BundledPluginsDirectory"/>) and those
/// added in <see cref="KrakarrPaths.PluginsDirectory"/>, each in the folder of its kind, where one with the same file name replaces
/// a bundled one. Each is either <c>Name.dll</c>, or <c>Name/Name.dll</c> with the libraries it needs next to it. They are found at
/// startup and by <see cref="ScanAsync"/>, and can be unloaded and loaded while Krakarr runs. A plugin is code with all of
/// Krakarr's rights, so the folder can't be written through the API: it takes access to the server.
/// </summary>
/// <typeparam name="TProvider">The contract plugins implement.</typeparam>
/// <typeparam name="TSettings">Where the unloaded plugins of this kind are stored.</typeparam>
public abstract class PluginHost<TProvider, TSettings>(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger logger)
    : IPluginHost, IDisposable
    where TProvider : class
    where TSettings : class, IPluginSettings, new()
{
    private sealed record Found(string Id, string? File, string? Problem, string Stamp, bool Bundled = false);

    private sealed record Entry(Found Found, LoadedPlugin? Plugin, string? Error)
    {
        private PluginState State => this switch
        {
            { Plugin: not null } => PluginState.Loaded,
            { Error: not null } => PluginState.Failed,
            _ => PluginState.Unloaded,
        };

        public PluginInfo Info => new(
            Found.Id, State, Plugin?.Version, Error, Plugin?.Providers.Select(p => p.DisplayName).ToList() ?? [], Found.Bundled);
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyList<Entry> _entries = [];
    private volatile IReadOnlyList<TProvider> _providers = [];

    public abstract string Kind { get; }
    public abstract string Label { get; }
    public abstract string SettingsLink { get; }
    public string PluginsDirectory => Path.Combine(paths.PluginsDirectory, Kind);

    /// <summary>Names providers of this kind can't have.</summary>
    protected virtual IReadOnlyCollection<string> ReservedNames => [];

    public virtual Task<bool> InUseAsync(ISettingsService settings, CancellationToken ct = default) => Task.FromResult(true);

    /// <summary>
    /// Puts a provider behind the proxy the rest of Krakarr sees, which must implement <typeparamref name="TProvider"/>. Throw a
    /// <see cref="PluginLoadException"/> when what it declares can't be used.
    /// </summary>
    protected abstract PluginProxy Wrap(LoadedPlugin plugin, TProvider provider);

    /// <summary>The providers of the plugins loaded right now. Ask again for every search: plugins come and go.</summary>
    public IReadOnlyList<TProvider> Providers => _providers;

    public IReadOnlyList<PluginInfo> List() => _entries.Select(e => e.Info).ToList();

    public Task ScanAsync(CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(PluginsDirectory);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Mounted read-only, as it should be when there are plugins; without the folder there are none.
        }

        return UpdateAsync(null, null, ct);
    }

    public Task<bool> LoadAsync(string id, CancellationToken ct = default) => UpdateAsync(id, false, ct);

    public Task<bool> UnloadAsync(string id, CancellationToken ct = default) => UpdateAsync(id, true, ct);

    /// <param name="only">The one plugin to look at; null for all.</param>
    /// <param name="unload">Whether <paramref name="only"/> is to be unloaded from now on.</param>
    private async Task<bool> UpdateAsync(string? only, bool? unload, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var found = Discover().Where(f => only is null || SameId(f.Id, only)).ToList();
            if (only is not null && found.Count == 0 && !_entries.Any(e => SameId(e.Found.Id, only))) return false;

            var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
            var unloaded = new HashSet<string>((await settings.GetAsync<TSettings>(ct)).Unloaded, StringComparer.OrdinalIgnoreCase);
            if (only is not null && (unload == true ? unloaded.Add(only) : unloaded.Remove(only)))
                await settings.SaveAsync(new TSettings { Unloaded = [.. unloaded.Order(StringComparer.OrdinalIgnoreCase)] }, ct);

            var builtIn = scope.ServiceProvider.GetServices<TProvider>().Select(NameOf);
            Apply(found, unloaded, builtIn, only);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Apply(List<Found> found, HashSet<string> unloaded, IEnumerable<string> builtIn, string? only)
    {
        // What stays as it is: the plugins not asked about, and loaded ones whose files didn't change.
        var kept = _entries.Where(e => only is not null && !SameId(e.Found.Id, only)
            || (e.Plugin is not null && !unloaded.Contains(e.Found.Id) && found.Contains(e.Found))).ToList();
        var dropped = _entries.Except(kept).Where(e => e.Plugin is not null).ToList();
        Publish(kept);
        foreach (var entry in dropped)
        {
            entry.Plugin!.Retire();
            logger.LogInformation("The {Kind} plugin {Plugin} was unloaded", Label, entry.Found.Id);
        }

        var names = builtIn.Concat(_entries.SelectMany(e => e.Plugin?.Providers ?? []).Select(p => p.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Bundled ones first, so an added plugin can't take the name of a bundled provider unless that one is unloaded.
        foreach (var plugin in found.Where(f => !kept.Any(k => SameId(k.Found.Id, f.Id))).OrderByDescending(f => f.Bundled))
        {
            var entry = unloaded.Contains(plugin.Id) ? new Entry(plugin, null, null) : Load(plugin, names);
            names.UnionWith(entry.Plugin?.Providers.Select(p => p.Name) ?? []);
            kept.Add(entry);
        }

        Publish(kept);
    }

    /// <summary>Name of a provider that comes from the container rather than from a plugin.</summary>
    protected abstract string NameOf(TProvider provider);

    private void Publish(List<Entry> entries)
    {
        _entries = entries.OrderByDescending(e => e.Found.Bundled).ThenBy(e => e.Found.Id, StringComparer.OrdinalIgnoreCase).ToList();
        _providers = _entries.SelectMany(e => e.Plugin?.Providers ?? []).Cast<TProvider>().ToList();
    }

    private Entry Load(Found found, HashSet<string> names)
    {
        var error = found.Problem;
        if (found.File is not null)
        {
            try
            {
                var plugin = LoadedPlugin.Load(new PluginFile(Kind, found.Id, found.File, found.Bundled), typeof(TProvider),
                    (p, instance) => Wrap(p, (TProvider)instance), ReservedNames, names, services, logger);
                logger.LogInformation("The {Kind} plugin {Plugin} {Version} was loaded: {Providers}",
                    Label, found.Id, plugin.Version, string.Join(", ", plugin.Providers.Select(p => p.DisplayName)));
                return new Entry(found, plugin, null);
            }
            catch (Exception ex) // whatever a plugin does wrong must not stop Krakarr
            {
                error = Describe(ex);
            }
        }

        logger.LogWarning("The {Kind} plugin {Plugin} could not be loaded: {Problem}", Label, found.Id, error);
        return new Entry(found, null, error);
    }

    private static string Describe(Exception ex) => ex switch
    {
        PluginLoadException => ex.Message,
        TargetInvocationException { InnerException: { } inner } => Describe(inner),
        BadImageFormatException => "It isn't a .NET library.",
        ReflectionTypeLoadException { LoaderExceptions: [{ } first, ..] } => $"It doesn't fit this version of Krakarr, or a library is missing: {first.Message}",
        TypeLoadException or MissingMemberException => $"It was built for another version of Krakarr: {ex.Message}",
        _ => ex.Message,
    };

    /// <summary>A plugin in the plugins folder wins over the bundled one of the same name.</summary>
    private List<Found> Discover() =>
        DiscoverIn(PluginsDirectory)
            .Concat(DiscoverIn(Path.Combine(paths.BundledPluginsDirectory, Kind)).Select(f => f with { Bundled = true }))
            .DistinctBy(f => f.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private List<Found> DiscoverIn(string directory)
    {
        var root = new DirectoryInfo(directory);
        if (!root.Exists) return [];
        try
        {
            // A folder wins over a DLL of the same name.
            return root.EnumerateDirectories().Where(d => !d.Name.StartsWith('.')).Select(InFolder)
                .Concat(Libraries(root).Select(f => new Found(Path.GetFileNameWithoutExtension(f.Name), f.FullName, null, Stamp([f]))))
                .DistinctBy(f => f.Id, StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f.Id, StringComparer.OrdinalIgnoreCase) // the same one wins each time when two have the same provider
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot read the {Kind} plugins in {Directory}: {Message}", Label, directory, ex.Message);
            return [];
        }
    }

    private static Found InFolder(DirectoryInfo folder)
    {
        try
        {
            var libraries = Libraries(folder).ToList();
            var main = libraries.Find(f => SameId(Path.GetFileNameWithoutExtension(f.Name), folder.Name)) ?? (libraries.Count == 1 ? libraries[0] : null);
            return new Found(folder.Name, main?.FullName, main is null ? $"Its folder has no {folder.Name}.dll." : null, Stamp(libraries));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Found(folder.Name, null, $"Its folder can't be read: {ex.Message}", string.Empty);
        }
    }

    private static IEnumerable<FileInfo> Libraries(DirectoryInfo folder) =>
        folder.EnumerateFiles("*.dll").Where(f => !f.Name.StartsWith('.')); // "._Name.dll" is macOS metadata

    /// <summary>Changes when a file is replaced, added or removed.</summary>
    private static string Stamp(IEnumerable<FileInfo> files) =>
        string.Join('|', files.OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;
        foreach (var entry in _entries) entry.Plugin?.Retire();
        _entries = [];
        _providers = [];
        _gate.Dispose();
    }
}
