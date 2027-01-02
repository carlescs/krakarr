using Krakarr.Core.Domain;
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
            .Where(c => c.LastError is not null && (c.Name == selected || c.IsActive))
            .Select(c => c.Name == selected
                ? new HealthProblem(c.Name, HealthSeverity.Error,
                    $"{Label(c)} is not working, so nothing can be downloaded: {c.LastError}", "/settings/downloads")
                : new HealthProblem(c.Name, HealthSeverity.Warning,
                    LeftoverProblem(c), "/downloads"))
            .ToList();
        return problems;
    }

    /// <summary>What is wrong with a client that isn't the selected one but has downloads.</summary>
    private static string LeftoverProblem(IDownloadClientImpl client) => client.Name == DownloadClients.Direct
        ? $"Direct downloads are not working: {client.LastError}"
        : $"{Label(client)} still has downloads from before switching clients but is not working: {client.LastError}";

    private static string Label(IDownloadClientImpl client) => client.Name == DownloadClients.Embedded ? "The built-in download client" : client.DisplayName;
}
