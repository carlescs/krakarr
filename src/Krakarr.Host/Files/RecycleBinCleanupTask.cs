using Krakarr.Core.Configuration;
using Krakarr.Core.Jobs;
using Krakarr.Data;
using Krakarr.Media.Files;

namespace Krakarr.Host.Files;

/// <summary>Empties the recycle bin of files deleted more than <see cref="MediaManagementSettings.RecycleBinCleanupDays"/> days ago.</summary>
public sealed class RecycleBinCleanupTask(ISettingsService settings, TimeProvider time, ILogger<RecycleBinCleanupTask> logger) : IScheduledTask
{
    public string Name => "Clean up recycle bin";
    public TimeSpan Interval => TimeSpan.FromDays(1);
    public TimeSpan InitialDelay => TimeSpan.FromMinutes(15);

    /// <summary>Not scheduled without a recycle bin, or when it is never cleaned up.</summary>
    public async ValueTask<TimeSpan?> GetIntervalAsync(CancellationToken cancellationToken) =>
        await settings.GetAsync<MediaManagementSettings>(cancellationToken) is { RecycleBinPath.Length: > 0, RecycleBinCleanupDays: > 0 } ? Interval : null;

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var media = await settings.GetAsync<MediaManagementSettings>(cancellationToken);
        if (string.IsNullOrWhiteSpace(media.RecycleBinPath)) return;
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var (deleted, errors) = RecycleBin.CleanUp(media.RecycleBinPath, media.RecycleBinCleanupDays, today, cancellationToken);
        if (deleted > 0) logger.LogInformation("Deleted {Count} day(s) of files from the recycle bin {Path}", deleted, media.RecycleBinPath);
        foreach (var error in errors) logger.LogWarning(error, "Could not clean up part of the recycle bin {Path}", media.RecycleBinPath);
    }
}
