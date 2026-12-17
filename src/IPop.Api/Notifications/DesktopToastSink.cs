using IPop.Infrastructure.Notifications.Push;
using Microsoft.AspNetCore.SignalR;

namespace IPop.Api.Notifications;

/// Chat toasts for the iPop Notifier app: same payload as the browser toast, sent to the user's hub connections.
public sealed class DesktopToastSink(IHubContext<NotificationHub> hub) : IDesktopToastSink
{
    public Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct) =>
        hub.Clients.User(userId.ToString()).SendAsync("desktopToast", payload, ct);

    public Task TicketChatReadAsync(Guid userId, IReadOnlyList<string> ticketRefs, CancellationToken ct) =>
        hub.Clients.User(userId.ToString()).SendAsync("ticketChatRead", ticketRefs, ct);

    /// A chat room was read (web, phone or the app): the Notifier closes that room's popup and toast. Event "chatRead",
    /// payload { roomId }. Sent by the chat side: ChatHub.MarkRead and POST /api/chat/rooms/{id}/read call it for the
    /// reader after the read position moves. An older Notifier without the handler simply ignores the event.
    public Task ChatReadAsync(Guid userId, Guid roomId, CancellationToken ct) =>
        hub.Clients.User(userId.ToString()).SendAsync("chatRead", new { roomId }, ct);
}
