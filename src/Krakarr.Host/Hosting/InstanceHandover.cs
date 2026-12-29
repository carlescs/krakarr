using Krakarr.Core.Configuration;
using Krakarr.Core.Hosting;
using Krakarr.Data;

namespace Krakarr.Host.Hosting;

/// <summary>On standby (see <see cref="InstanceLease"/>), waits for the other instance to exit and takes its work over.</summary>
public sealed class InstanceHandover(
    InstanceLease instance,
    SettingsCache settings,
    KrakarrPaths paths,
    ILogger<InstanceHandover> logger) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (instance.Problem is { } problem)
            logger.LogWarning("Could not lock {File}, so a second Krakarr on this folder would not be noticed: {Problem}", paths.InstanceLockFile, problem);
        if (instance.IsActive) return;

        logger.LogInformation("Another Krakarr is using {Config}; on standby until it stops", paths.ConfigDirectory);
        // The other instance may have saved settings since this one read them.
        await instance.TakeOverAsync(settings.Clear, Poll, stoppingToken);
        logger.LogInformation("The other Krakarr stopped; background work starts here");
        if (File.Exists(paths.PendingRestoreFile) || File.Exists(paths.PendingDatabaseSwitchFile))
            logger.LogWarning("A backup restore or database switch is waiting; it needs a full restart, not a rolling update. Restart Krakarr to apply it");
    }
}
