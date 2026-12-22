using IPop.Application.Notifications;
using Microsoft.AspNetCore.SignalR;

namespace IPop.Api.Notifications;

/// <summary>
/// SignalR implementation of INotificationRealtimeBroadcaster: pushes each new
/// notification to the recipient's own connections via hub (Clients.User).
/// The client hooks "notificationReceived" on /hubs/notification to bump its
/// badge and refresh the inbox.
/// </summary>
public class NotificationBroadcaster(Microsoft.AspNetCore.SignalR.IHubContext<NotificationHub> hub)
    : INotificationRealtimeBroadcaster
{
    public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default)
    {
        if (deliveries.Count == 0) return Task.CompletedTask;
        // Per-recipient fan-out: each user's connections get only their own state.
        return Task.WhenAll(deliveries.Select(d => SendAsync(d, ct)));
    }

    /// A meeting passcode goes only to iPop open in a browser; the Notifier gets the same notice without it.
    private Task SendAsync(NotificationDeliveryState d, CancellationToken ct)
    {
        var user = d.UserId.ToString();
        var hidden = PasscodeMask.Hide(d);
        if (hidden == d) return hub.Clients.User(user).SendAsync("notificationReceived", d, ct);
        return Task.WhenAll(
            hub.Clients.Group(NotificationHub.ReaderGroup(user, inApp: true)).SendAsync("notificationReceived", d, ct),
            hub.Clients.Group(NotificationHub.ReaderGroup(user, inApp: false)).SendAsync("notificationReceived", hidden, ct));
    }
}
