using System.Diagnostics;
using System.Linq.Expressions;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Krakarr.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Data;

/// <summary>Runs pending download imports with consistent telemetry and error handling.</summary>
public static class DownloadImportRunner
{
    public static async Task ExecuteAsync(
        KrakarrDbContext db,
        Expression<Func<Download, bool>> ofMediaType,
        string mediaType,
        Func<Download, CancellationToken, Task> importAsync,
        Func<Download, string, CancellationToken, Task> failAsync,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var pending = await db.Downloads
            .Where(ofMediaType)
            .Where(d => d.CompletedAt != null && !d.Imported && d.ImportMessage == null)
            .ToListAsync(cancellationToken);

        foreach (var download in pending)
        {
            using var activity = KrakarrTelemetry.ActivitySource.StartActivity($"import {mediaType}", ActivityKind.Internal, parentContext: default);
            activity?.SetTag(KrakarrTelemetry.MediaTypeTag, mediaType);
            activity?.SetTag("krakarr.download.name", download.Name);
            activity?.SetTag("krakarr.download.info_hash", download.InfoHash);
            activity?.SetTag(KrakarrTelemetry.IndexerTag, download.IndexerName);
            try
            {
                await importAsync(download, cancellationToken);
                activity?.SetTag("krakarr.import.message", download.ImportMessage);
                if (!download.Imported) activity?.SetStatus(ActivityStatusCode.Error, download.ImportMessage);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                activity.RecordException(ex);
                logger.LogError(ex, "Import of {Name} failed", download.Name);
                await failAsync(download, $"Import failed: {PublicError.Describe(ex)}", cancellationToken);
            }
        }
    }
}
