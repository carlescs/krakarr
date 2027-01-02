using Krakarr.Core.Events;
using Krakarr.Notifications.Plugins;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Notifications;

public static class NotificationsModule
{
    public static IServiceCollection AddKrakarrNotifications(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // No redirects, which would carry tokens to another server, and no request logs, as some addresses hold a token.
        services.AddHttpClient(HttpNotificationService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddPluginHost<NotificationPlugins>();
        services.AddSingleton<NotificationSender>();
        services.AddSingleton<NotificationDispatcher>();
        services.AddSingleton<IHistoryObserver>(sp => sp.GetRequiredService<NotificationDispatcher>());
        services.AddHostedService(sp => sp.GetRequiredService<NotificationDispatcher>());
        return services;
    }
}
