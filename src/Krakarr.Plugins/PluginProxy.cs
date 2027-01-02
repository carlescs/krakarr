using Krakarr.Core.Http;
using Microsoft.Extensions.Logging;

namespace Krakarr.Plugins;

/// <summary>
/// Stands between Krakarr and a plugin's provider: whatever the plugin throws comes out as the kind's own exception, and after
/// unloading it only says so. A kind derives from it and implements its contract, making every call into the plugin through
/// <see cref="CallAsync{T}"/> or <see cref="Ask{T}"/>. What those return must not be of a type the plugin defines, or the plugin
/// can't be freed while the result is in use.
/// </summary>
public abstract class PluginProxy(LoadedPlugin plugin, string name, string? displayName, ILogger logger)
{
    public string PluginId => plugin.Id;
    public bool Bundled => plugin.Bundled;
    /// <summary>Identifies the provider in settings, so it is read once and can't change.</summary>
    public string Name { get; } = name;
    public string DisplayName { get; } = string.IsNullOrWhiteSpace(displayName) ? name : displayName;

    /// <summary>The exception callers of this kind expect.</summary>
    protected abstract Exception Failure(string message);

    /// <summary>True for an exception callers of this kind expect, which passes unchanged.</summary>
    protected abstract bool IsFailure(Exception ex);

    protected async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        if (!plugin.TryEnter()) throw Failure($"{DisplayName} was unloaded");
        try
        {
            return await call();
        }
        catch (Exception ex) when (!IsFailure(ex) && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Plugin {Plugin} failed", PluginId);
            throw Failure($"{DisplayName} failed: {PublicError.Describe(ex)}");
        }
        finally
        {
            plugin.Exit();
        }
    }

    /// <summary>For quick questions, which have no answer (the default) when the plugin fails or is unloaded.</summary>
    protected T? Ask<T>(Func<T> question, string what)
    {
        if (!plugin.TryEnter()) return default;
        try
        {
            return question();
        }
        catch (Exception ex)
        {
            logger.LogWarning("Plugin {Plugin} failed its {What}: {Message}", PluginId, what, ex.Message);
            return default;
        }
        finally
        {
            plugin.Exit();
        }
    }
}
