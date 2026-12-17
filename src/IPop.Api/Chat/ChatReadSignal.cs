using IPop.Infrastructure.Notifications.Push;

namespace IPop.Api.Chat;

/// Tells the Notifier of the READER that a room was read (hub event "chatRead"), so its popup and toast close.
/// Sent to the reader's own connections only, never to the sender or the other members, so it leaks nothing
/// and is sent even when the reader has read receipts off. Fire-and-forget: a slow or failing sink must never
/// slow or fail MarkRead / POST /api/chat/rooms/{id}/read.
internal static class ChatReadSignal
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// Returns the background task so tests can await it; callers discard it.
    public static Task Send(IDesktopToastSink? sink, ILogger? logger, Guid readerId, Guid roomId)
    {
        if (sink is null || roomId == Guid.Empty) return Task.CompletedTask;
        var log = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        return Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(Timeout);
            try { await sink.ChatReadAsync(readerId, roomId, cts.Token).WaitAsync(cts.Token); }
            catch (OperationCanceledException) { log.LogWarning("chatRead to the Notifier timed out for room {RoomId}", roomId); }
            catch (Exception ex) { log.LogWarning(ex, "chatRead to the Notifier failed for room {RoomId}", roomId); }
        });
    }
}
