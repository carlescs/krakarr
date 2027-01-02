using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Core.Http;

/// <summary>
/// Logs the full exception of an outgoing request that got no answer, since callers only tell the user a summary
/// (<see cref="PublicError"/>). Names the host alone: paths and query strings can hold API keys.
/// </summary>
internal sealed class FailedRequestLogging(ILogger<FailedRequestLogging> logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Request to {Host} failed (trace id {TraceId})", request.RequestUri?.Authority, Activity.Current?.TraceId.ToString());
            throw;
        }
    }
}

public static class FailedRequestLoggingExtensions
{
    /// <summary>Logs failed requests of every named <see cref="HttpClient"/>.</summary>
    public static IServiceCollection AddKrakarrFailedRequestLogging(this IServiceCollection services)
    {
        services.AddTransient<FailedRequestLogging>();
        return services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler<FailedRequestLogging>());
    }
}
