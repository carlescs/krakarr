using Krakarr.Core.Configuration;
using Krakarr.Core.Health;
using Krakarr.Core.Jobs;
using Krakarr.Core.Metadata;
using Krakarr.Data;
using Krakarr.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Ratings;

public static class RatingsModule
{
    /// <summary>The HTTP client for requests to a provider's service. It has no base address.</summary>
    public const string HttpClientName = "ratings";

    public static IServiceCollection AddKrakarrRatings(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddPluginHost<RatingsPlugins>();
        services.AddSingleton<RatingsDirectory>();
        services.AddHttpClient(HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Krakarr/0.1");
        });
        services.AddSingleton<RatingsService>();
        services.AddScoped<IHealthCheck, RatingsHealthCheck>();
        services.AddScheduledTask<RatingsRefreshTask>();
        return services;
    }

    /// <summary>
    /// <c>GET /api/v1/ratings/{imdbId}</c>: scores and facts (<see cref="RatingsInfo"/>), or 204 when ratings are off or the provider
    /// has nothing. Readable by every user: detail and preview pages show them. Library titles carry a stored copy in
    /// their own DTO, so pages only call this for titles outside the library or not looked up yet.
    /// </summary>
    public static IEndpointRouteBuilder MapRatingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/ratings/{imdbId}", async (string imdbId, ISettingsService settings, RatingsService ratings, CancellationToken ct) =>
        {
            if (!RatingsService.ImdbIdPattern().IsMatch(imdbId)) return Results.BadRequest();
            var result = await ratings.GetAsync(await settings.GetAsync<MetadataSettings>(ct), imdbId, ct);
            return result is null ? Results.NoContent() : Results.Ok(result);
        }).WithTags("Ratings");
        return app;
    }
}
