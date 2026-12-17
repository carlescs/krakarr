using Krakarr.Core.Health;
using Krakarr.Core.Jobs;
using Krakarr.Core.MediaServers;
using Krakarr.Core.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Transcoding;

public static class TranscodingModule
{
    public static IServiceCollection AddKrakarrTranscoding(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMediaServerNotifier, NullMediaServerNotifier>();
        services.AddSingleton<EncoderDetection>();
        services.AddSingleton<TranscodeImportWatermark>();
        services.AddSingleton<TranscodeScanRequests>();
        services.AddSingleton<TranscodeWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<TranscodeWorker>());
        services.AddHostedService<TranscodeProgressRelay>();
        services.AddScoped<TranscodeLibrary>();
        services.AddScoped<TranscodeScanner>();
        services.AddScoped<TranscodeRunner>();
        services.AddScoped<TranscodeStatistics>();
        services.AddScheduledTask<TranscodeScanTask>();
        services.AddScheduledTask<TranscodeImportTask>();
        services.AddScoped<IHealthCheck, TranscodeHealthCheck>();
        services.AddScoped<INotificationSource, TranscodeNotificationSource>();
        return services;
    }
}
