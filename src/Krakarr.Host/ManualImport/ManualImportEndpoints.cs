using Krakarr.Core.Jobs;
using Krakarr.Downloads.QBittorrent;
using Krakarr.Host.Auth;

namespace Krakarr.Host.ManualImport;

/// <summary>Interactive import: list the videos of a download or folder, then import them as what the user says they are.</summary>
public static class ManualImportEndpoints
{
    public static IEndpointRouteBuilder MapManualImportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/manual-import").WithTags("Manual import");
        group.MapGet("/", (int? downloadId, string? path, ManualImportService service, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await service.ScanAsync(new ManualImportOrigin(downloadId, path), ct))));
        group.MapPost("/", (ManualImportRequest req, HttpContext http, ManualImportService service, ICommandQueue commands, BackgroundTasks tasks, CancellationToken ct) =>
            RunAsync(() => QueueAsync(req, http, service, commands, tasks, ct)));
        return app;
    }

    /// <summary>Copying and unpacking can take minutes, so the import runs in the background and reports to the tasks menu.</summary>
    private static async Task<IResult> QueueAsync(ManualImportRequest req, HttpContext http, ManualImportService service, ICommandQueue commands, BackgroundTasks tasks,
        CancellationToken ct)
    {
        await service.CheckAsync(req, ct);
        var name = $"Import {req.Files!.Count} file(s)";
        var taskId = $"manual-import.{Guid.NewGuid():N}";
        var cancel = tasks.Queue(taskId, "import", name, link: null, http.User.GetUserId());
        var command = commands.Enqueue($"Manual import: {req.Files.Count} file(s)", async (sp, token) =>
        {
            if (cancel.IsCancellationRequested) return BackgroundTasks.CancelledMessage; // cancelled while queued
            tasks.Stage(taskId, "Importing files…");
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, cancel);
                var result = await sp.GetRequiredService<ManualImportService>().ImportAsync(req, percent => tasks.Report(taskId, percent), stop.Token);
                var message = result.Cancelled ? $"{BackgroundTasks.CancelledMessage}: {result.Summary}" : result.Summary;
                tasks.Complete(taskId, success: result.Problems.Count == 0, message, result.Cancelled);
                return message;
            }
            catch (Exception ex)
            {
                tasks.Complete(taskId, success: false, ex.Message);
                throw;
            }
        });
        return Results.Accepted(value: command);
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (ex is QBittorrentException or HttpRequestException)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
