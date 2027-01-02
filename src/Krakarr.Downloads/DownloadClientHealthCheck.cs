using Krakarr.Core.Configuration;
using Krakarr.Core.Health;

namespace Krakarr.Downloads;

/// <summary>
/// The download client can't be reached or didn't start, from the error each client keeps from its last sync (no
/// network calls here).
/// </summary>
public sealed class DownloadClientHealthCheck(DownloadClientRouter router) : IHealthCheck
{
    public string Id => "downloadclient";
    public string Name => "Download client";

    public async Task<IReadOnlyList<HealthProblem>> CheckAsync(CancellationToken ct = default)
    {
        var selected = (await router.GetSettingsAsync(ct)).Client;
        var problems = router.All
            .Where(c => c.LastError is not null && (c.Kind == selected || c.IsActive))
            .Select(c => c.Kind == selected
                ? new HealthProblem(c.Kind.ToString(), HealthSeverity.Error,
                    $"{Label(c.Kind)} is not working, so nothing can be downloaded: {c.LastError}", "/settings/downloads")
                : new HealthProblem(c.Kind.ToString(), HealthSeverity.Warning,
                    LeftoverProblem(c.Kind, c.LastError), "/downloads"))
            .ToList();
        return problems;
    }

    /// <summary>What is wrong with a client that isn't the selected one but has downloads.</summary>
    private static string LeftoverProblem(DownloadClientKind kind, string? error) => kind == DownloadClientKind.Direct
        ? $"Direct downloads are not working: {error}"
        : $"{Label(kind)} still has downloads from before switching clients but is not working: {error}";

    private static string Label(DownloadClientKind kind) => kind == DownloadClientKind.QBittorrent ? "qBittorrent" : "The built-in download client";
}
