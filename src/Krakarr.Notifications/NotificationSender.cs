using Krakarr.Core.Plugins;
using Krakarr.Notifications.Plugins;

namespace Krakarr.Notifications;

/// <summary>The services messages can be sent to, and sending one once. They come and go with their plugins, so look them up each time.</summary>
public sealed class NotificationSender(NotificationPlugins plugins)
{
    public IReadOnlyList<INotificationService> Services => plugins.Providers;

    /// <summary>The service with this name; null while its plugin isn't loaded.</summary>
    public INotificationService? Find(string? name) => Services.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    public async Task<NotificationDelivery> SendAsync(INotificationService service, PluginValues settings, NotificationMessage message, CancellationToken ct)
    {
        if (Problem(service, settings) is { } problem) return new(false, problem);
        try
        {
            return await service.SendAsync(settings, message, ct);
        }
        catch (NotificationServiceException ex)
        {
            return new(false, ex.Message);
        }
    }

    /// <summary>Why <paramref name="service"/> can't send with these settings, or null.</summary>
    public static string? Problem(INotificationService service, PluginValues settings)
    {
        var fields = service.Descriptor.Fields;
        if (PluginFields.Problem(fields, settings) is { } problem) return problem;
        var missing = fields.FirstOrDefault(f => f.Required && !settings.Has(f.Key));
        return missing is null ? service.Problem(settings) : $"{service.DisplayName} needs: {missing.Label}";
    }
}
