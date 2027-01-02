using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;
using Krakarr.Plugins;
using Microsoft.Extensions.Logging;

namespace Krakarr.Subtitles.Plugins;

/// <summary>A plugin's subtitle provider as the rest of Krakarr sees it.</summary>
internal sealed class PluginSubtitleProvider : PluginProxy, ISubtitleProvider
{
    private readonly ISubtitleProvider _inner;

    public PluginSubtitleProvider(LoadedPlugin plugin, ISubtitleProvider inner, ILogger logger) : base(plugin, inner.Name, inner.DisplayName, logger)
    {
        _inner = inner;
        // Copied, so the plugin can't change it after it was checked.
        var descriptor = inner.Descriptor;
        Descriptor = descriptor with { Fields = descriptor.Fields?.ToList() };
        var fields = SubtitleProviderFields.Of(Descriptor);
        if (PluginFields.DeclarationProblem(fields) is { } problem) throw new PluginLoadException($"The provider '{Name}' can't be used: {problem}.");
        ExtraFields = fields.Where(f => !SubtitleProviderFields.IsStandard(f.Key)).ToList();
    }

    public SubtitleProviderDescriptor Descriptor { get; }
    public IReadOnlyList<PluginField> ExtraFields { get; }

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

    protected override Exception Failure(string message) => new SubtitleProviderException(message);

    protected override bool IsFailure(Exception ex) => ex is SubtitleProviderException;
}
