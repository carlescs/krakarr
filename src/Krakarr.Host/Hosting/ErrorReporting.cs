using System.Diagnostics;
using Krakarr.Core.Logging;
using Microsoft.AspNetCore.Diagnostics;

namespace Krakarr.Host.Hosting;

/// <summary>
/// Ties error responses to the log: every problem response carries a <c>traceId</c>, and server errors are logged with the
/// same id, so what the user sees can be looked up without the response giving away details.
/// </summary>
public static class ErrorReporting
{
    private const string LogCategory = "Krakarr.Errors";

    public static IServiceCollection AddKrakarrErrorReporting(this IServiceCollection services) => services
        .AddProblemDetails(o => o.CustomizeProblemDetails = Customize)
        .AddExceptionHandler<ExceptionLog>()
        // ExceptionLog replaces the middleware's own entry, which lacks the trace id.
        .Configure<ExceptionHandlerOptions>(o => o.SuppressDiagnosticsCallback = _ => true);

    private static void Customize(ProblemDetailsContext context)
    {
        var http = context.HttpContext;
        var problem = context.ProblemDetails;
        problem.Extensions["traceId"] = TraceId(http);
        if (problem.Status < StatusCodes.Status500InternalServerError || http.Features.Get<IExceptionHandlerFeature>() is not null) return;

        Logger(http).LogWarning("{Method} {Path} answered {Status}: {Detail} (trace id {TraceId})",
            LogValue.Clean(http.Request.Method), LogValue.Clean(http.Request.Path), problem.Status, LogValue.Clean(problem.Detail), TraceId(http));
    }

    private static string TraceId(HttpContext http) => Activity.Current?.TraceId.ToString() ?? http.TraceIdentifier;

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory);

    private sealed class ExceptionLog : IExceptionHandler
    {
        /// <summary>Only logs; returning false leaves the (detail-free) response to the default handler.</summary>
        public ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            Logger(httpContext).LogError(exception, "{Method} {Path} failed (trace id {TraceId})",
                LogValue.Clean(httpContext.Request.Method), LogValue.Clean(httpContext.Request.Path), TraceId(httpContext));
            return ValueTask.FromResult(false);
        }
    }
}
