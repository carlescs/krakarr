using System.Reflection;
using System.Runtime.Loader;

namespace Krakarr.Plugins;

/// <summary>
/// Holds one plugin and the libraries next to it, apart from Krakarr's own, so they can be unloaded again. Assemblies are
/// read into memory rather than mapped, so their files can be replaced while the plugin runs.
/// </summary>
internal sealed class PluginLoadContext(string kind, string id, string mainFile) : AssemblyLoadContext(NameOf(kind, id), isCollectible: true)
{
    public static string NameOf(string kind, string id) => $"plugin:{kind}:{id}";

    /// <summary>
    /// Types a plugin exchanges with Krakarr live in these assemblies: a copy next to the plugin must not win, or its
    /// contract would be another type than ours.
    /// </summary>
    private static readonly string[] SharedPrefixes = ["Krakarr.", "Microsoft.Extensions.", "System."];

    private readonly AssemblyDependencyResolver _resolver = new(mainFile);

    public Assembly LoadMain() => LoadFile(mainFile);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (SharedPrefixes.Any(p => assemblyName.Name?.StartsWith(p, StringComparison.Ordinal) == true))
        {
            try
            {
                return Default.LoadFromAssemblyName(assemblyName);
            }
            catch (FileNotFoundException)
            {
                // Not one of ours: the plugin has to bring it.
            }
        }

        // Null falls back to Krakarr's own assemblies.
        return _resolver.ResolveAssemblyToPath(assemblyName) is { } path ? LoadFile(path) : null;
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
        _resolver.ResolveUnmanagedDllToPath(unmanagedDllName) is { } path ? LoadUnmanagedDllFromPath(path) : 0;

    private Assembly LoadFile(string path)
    {
        using var file = File.OpenRead(path);
        return LoadFromStream(file);
    }
}
