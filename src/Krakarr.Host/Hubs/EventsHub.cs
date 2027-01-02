using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Host.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Krakarr.Host.Hubs;

[Authorize]
public sealed class EventsHub : Hub
{
    /// <summary>Admins and managers: receive download, command and history events.</summary>
    public const string StaffGroup = "staff";

    public override async Task OnConnectedAsync()
    {
        if (Context.User?.GetRole() is UserRole.Admin or UserRole.Manager)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, StaffGroup);
        }

        await base.OnConnectedAsync();
    }
}

public sealed class SignalREventHub(IHubContext<EventsHub> hub, IEnumerable<IHistoryObserver> historyObservers) : IEventHub
{
    /// <summary>Library changes every signed-in user may see; everything else (downloads, commands, history) is staff only.</summary>
    private static readonly HashSet<string> PublicEvents =
        [EventNames.MovieUpdated, EventNames.SeriesUpdated, EventNames.SubtitlesUpdated, EventNames.RequestsUpdated, EventNames.NotificationsUpdated,
         EventNames.LibrariesUpdated];

    public Task PublishAsync(string eventName, object? payload, CancellationToken cancellationToken = default)
    {
        if (eventName == EventNames.HistoryAdded && payload is HistoryEntry entry)
        {
            foreach (var observer in historyObservers) observer.Added(entry);
        }

        return (PublicEvents.Contains(eventName) ? hub.Clients.All : hub.Clients.Group(EventsHub.StaffGroup))
            .SendAsync(eventName, payload, cancellationToken);
    }

    /// <summary>SignalR's user id is the sign-in's NameIdentifier claim, i.e. the Krakarr user id.</summary>
    public Task PublishToUserAsync(int userId, string eventName, object? payload, CancellationToken cancellationToken = default) =>
        hub.Clients.User(userId.ToString(System.Globalization.CultureInfo.InvariantCulture)).SendAsync(eventName, payload, cancellationToken);
}
