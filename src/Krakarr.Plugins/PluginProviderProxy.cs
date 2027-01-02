using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;
using Microsoft.Extensions.Logging;

namespace Krakarr.Plugins;

/// <summary>The part of a <see cref="PluginProxy"/> that every <see cref="IPluginProvider"/> needs. Its calls fail with a <see cref="MetadataException"/>.</summary>
public abstract class PluginProviderProxy : PluginProxy, IPluginProvider
{
    private readonly IPluginProvider _inner;

    protected PluginProviderProxy(LoadedPlugin plugin, IPluginProvider inner, ILogger logger) : base(plugin, inner.Name, inner.DisplayName, logger)
    {
        _inner = inner;
        Hint = inner.Hint;
        // Copied, so the plugin can't change them after they were checked.
        Fields = inner.Fields.Select(f => f with { Options = f.Options?.ToList() }).ToList();
        if (PluginFields.DeclarationProblem(Fields) is { } problem) throw new PluginLoadException($"The provider '{Name}' can't be used: {problem}.");
    }

    public IReadOnlyList<PluginField> Fields { get; }

    public string? Hint { get; }

    public string? Problem(PluginValues settings) => Ask(() => _inner.Problem(settings), "settings check");

    /// <summary>Messages end up in the log and in responses, so what the plugin says never shows its keys.</summary>
    protected async Task<T> QueryAsync<T>(PluginValues settings, Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await CallAsync(call, ct);
        }
        catch (MetadataException ex) when (PluginFields.Redact(Fields, settings, ex.Message) is var message && message != ex.Message)
        {
            throw new MetadataException(message, ex.StatusCode);
        }
    }

    protected override Exception Failure(string message) => new MetadataException(message);

    protected override bool IsFailure(Exception ex) => ex is MetadataException;
}
