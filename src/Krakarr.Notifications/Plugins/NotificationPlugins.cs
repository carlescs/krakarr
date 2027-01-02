using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Notifications.Plugins;

/// <summary>Notification plugins an admin unloaded, by id.</summary>
public sealed record NotificationPluginSettings : IPluginSettings
{
    public static string SectionKey => "notifications.plugins";

    public List<string> Unloaded { get; init; } = [];
}

/// <summary>The notification services, which all come from plugins (see <see cref="PluginHost{TProvider, TSettings}"/>).</summary>
public sealed class NotificationPlugins(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger<NotificationPlugins> logger)
    : PluginHost<INotificationService, NotificationPluginSettings>(paths, scopes, services, logger)
{
    public override string Kind => "notifications";
    public override string Label => "notification";
    public override string SettingsLink => "/settings/notifications";

    protected override string NameOf(INotificationService provider) => provider.Name;

    protected override PluginProxy Wrap(LoadedPlugin plugin, INotificationService provider) => new PluginNotificationService(plugin, provider, logger);
}

/// <summary>A plugin's service failed or was unloaded; the message says which.</summary>
public sealed class NotificationServiceException(string message) : Exception(message);

/// <summary>A plugin's notification service as the rest of Krakarr sees it.</summary>
internal sealed class PluginNotificationService : PluginProxy, INotificationService
{
    private readonly INotificationService _inner;

    public PluginNotificationService(LoadedPlugin plugin, INotificationService inner, ILogger logger) : base(plugin, inner.Name, inner.DisplayName, logger)
    {
        _inner = inner;
        // Copied, so the plugin can't change it after it was checked.
        var descriptor = inner.Descriptor;
        Descriptor = descriptor with { Fields = descriptor.Fields.Select(f => f with { Options = f.Options?.ToList() }).ToList() };
        if (PluginFields.DeclarationProblem(Descriptor.Fields) is { } problem) throw new PluginLoadException($"The service '{Name}' can't be used: {problem}.");
    }

    public NotificationServiceDescriptor Descriptor { get; }

    public string? Problem(PluginValues settings) => Ask(() => _inner.Problem(settings), "settings check");

    public Task<NotificationDelivery> SendAsync(PluginValues settings, NotificationMessage message, CancellationToken ct = default) =>
        CallAsync(() => _inner.SendAsync(settings, message, ct), ct);

    protected override Exception Failure(string message) => new NotificationServiceException(message);

    protected override bool IsFailure(Exception ex) => ex is NotificationServiceException;
}
