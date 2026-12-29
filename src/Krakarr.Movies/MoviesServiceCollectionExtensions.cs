using Krakarr.Core.Jobs;
using Krakarr.Core.MediaServers;
using Krakarr.Core.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Movies;

public static class MoviesServiceCollectionExtensions
{
    public static IServiceCollection AddKrakarrMovies(this IServiceCollection services)
    {
        services.AddTmdbApi();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMediaServerNotifier, NullMediaServerNotifier>();
        services.TryAddSingleton<Krakarr.Core.Push.IPushNotifier, Krakarr.Core.Push.NullPushNotifier>();
        services.AddScoped<ITmdbClient, TmdbClient>();
        services.AddScoped<IMovieDiscovery, TmdbMovieDiscovery>();
        services.AddScoped<MovieService>();
        services.AddScoped<MovieOrganizer>();
        services.AddScoped<Downloads.IFailedDownloadSearch, MovieFailedDownloadSearch>();
        services.AddScoped<Downloads.IManualDownloadLinker, MovieDownloadLinker>();
        services.AddScoped<LibraryImport.MovieLibraryImport>();
        services.AddScheduledTask<MovieImportService>();
        services.AddScoped<Media.IManualImporter>(sp => sp.GetRequiredService<MovieImportService>());
        services.AddScheduledTask<MovieRssSyncTask>();
        services.AddScheduledTask<MovieRefreshTask>();
        return services;
    }
}
