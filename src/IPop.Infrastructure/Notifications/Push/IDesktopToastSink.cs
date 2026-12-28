namespace IPop.Infrastructure.Notifications.Push;

/// Delivers a toast to the iPop Notifier desktop app of one user (implemented in IPop.Api over the notification hub,
/// event "desktopToast"). Used for chat messages, which have no gateway notification of their own.
public interface IDesktopToastSink
{
    Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct);
    /// The chat of a ticket was read or answered: the app hides that ticket's toast (ref = my ticket id or iDesk id).
    Task TicketChatReadAsync(Guid userId, IReadOnlyList<string> ticketRefs, CancellationToken ct) => Task.CompletedTask;
    /// A chat room was read by this user somewhere (web, phone, Notifier): the app hides that room's popup and toast
    /// (hub event "chatRead", payload { roomId }). Default no-op so existing sinks keep working.
    Task ChatReadAsync(Guid userId, Guid roomId, CancellationToken ct) => Task.CompletedTask;
}
