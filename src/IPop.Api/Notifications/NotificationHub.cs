using IPop.Application.Realtime;
using Microsoft.AspNetCore.SignalR;

namespace IPop.Api.Notifications;

/// Thin broadcast shell — same contract as PresenceHub: the transport is a detail;
/// all sends go through NotificationBroadcaster so endpoints/services never touch
/// Hub types. Connections also join their user group so "notificationsChanged"
/// (read/unread/delete elsewhere) reaches the iPop Notifier, which only uses this hub.
public class NotificationHub : Microsoft.AspNetCore.SignalR.Hub
{
    /// A user's connections split by where the text is shown: iPop in a browser, or outside it (the Notifier).
    public static string ReaderGroup(string userId, bool inApp) => (inApp ? "notif-in:" : "notif-out:") + userId;

    public override async Task OnConnectedAsync()
    {
        var nik = Context.User?.FindFirst("nik")?.Value;
        if (!string.IsNullOrEmpty(nik))
            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeEvents.UserGroup(nik));
        if (Context.UserIdentifier is { Length: > 0 } userId)
            await Groups.AddToGroupAsync(Context.ConnectionId, ReaderGroup(userId, InAppClient.Is(Context.GetHttpContext())));
        await base.OnConnectedAsync();
    }
}
