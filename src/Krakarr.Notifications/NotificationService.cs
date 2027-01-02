using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;

namespace Krakarr.Notifications;

/// <param name="Hint">Where to find what the fields ask for.</param>
/// <param name="Fields">What the settings page asks for. A field that holds a secret, such as a webhook address anyone can post to, is a <see cref="PluginFieldType.Secret"/>.</param>
public sealed record NotificationServiceDescriptor(IReadOnlyList<PluginField> Fields, string? Hint = null);

/// <param name="Retry">Worth trying again: the service was unreachable, overloaded or asked to slow down.</param>
/// <param name="RetryAfter">How long the service asked to wait.</param>
public sealed record NotificationDelivery(bool Delivered, string? Problem = null, bool Retry = false, TimeSpan? RetryAfter = null);

/// <summary>
/// A kind of service messages can be sent to (Discord, ntfy…); the agents admins add use it by name. One instance serves every
/// agent and all calls. Plugins compile against this, so changing it breaks existing ones. A service that only sends an HTTP
/// request derives from <see cref="HttpNotificationService"/>.
/// </summary>
public interface INotificationService
{
    /// <summary>Stored with each agent, so it never changes: up to 32 lowercase letters, digits, '-' and '_'.</summary>
    string Name { get; }

    string DisplayName { get; }

    NotificationServiceDescriptor Descriptor { get; }

    /// <summary>
    /// Why these settings can't be used, as a sentence for the settings page, or null. Required fields are filled in, and every value
    /// fits its field's type.
    /// </summary>
    string? Problem(PluginValues settings) => null;

    /// <summary>Delivers a message once; Krakarr tries again when the result says so. The settings passed <see cref="Problem"/>.</summary>
    Task<NotificationDelivery> SendAsync(PluginValues settings, NotificationMessage message, CancellationToken ct = default);
}
