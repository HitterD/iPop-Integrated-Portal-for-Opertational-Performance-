using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

/// What notifications do when their source goes away: the text becomes "Message deleted", and toasts already on a screen
/// close. Everything is staged; the caller saves it with its own change (TargetNotifications.SaveSkippingDeletedAsync).
/// Access taken away from one person: TargetNotifications.StageRemoveForUserAsync.
public static class NotificationCleanup
{
    public const string DeletedText = "Message deleted";
    public const string TaskDeletedText = "Task deleted";

    /// The source is gone: a push that still waits is not sent.
    internal static bool IsDeletedText(string body) => body is DeletedText or TaskDeletedText;

    /// Toasts older than this are gone from Windows and phones anyway.
    public static readonly TimeSpan ToastLife = TimeSpan.FromDays(3);

    /// A message, comment or mail was deleted or recalled. Its notifications are the ones this module published with an
    /// idempotency key that is <paramref name="sourceKey"/> or starts with it + "-". Returns the people who have one.
    public static async Task<List<Guid>> StageMessageDeletedAsync(IPopDbContext db, string clientSlug, string sourceKey, CancellationToken ct)
    {
        var (key, prefix) = ($"{clientSlug}-{sourceKey}", $"{clientSlug}-{sourceKey}-");
        var rows = await db.NotificationRequests.Include(r => r.Deliveries)
            .Where(r => r.Client.ClientId == clientSlug && (r.IdempotencyKey == key || r.IdempotencyKey.StartsWith(prefix))).ToListAsync(ct);
        StageDeletedText(rows);
        foreach (var r in rows.Where(r => r.CreatedAt > DateTime.UtcNow - ToastLife))
            StageClose(db, r.Deliveries.Select(d => d.UserId).ToList(), $"notif:{r.Id:N}", r.Id);
        return rows.SelectMany(r => r.Deliveries).Select(d => d.UserId).Distinct().ToList();
    }

    /// Load the deliveries with the rows: what they wait for ends too.
    internal static void StageDeletedText(IEnumerable<NotificationRequest> rows, string text = DeletedText)
    {
        var now = DateTime.UtcNow;
        foreach (var r in rows)
        {
            r.Body = text;
            r.UpdatedAt = now;
            // Nobody can answer or sign it any more. Only these copies: others about the same thing still wait.
            foreach (var d in r.Deliveries.Where(d => d.Needs is not null && d.NeedsResolvedAt is null)) { d.NeedsResolvedAt = now; d.UpdatedAt = now; }
        }
    }

    /// Queues a "close" for toasts with this tag. The push worker sends it to the browsers and phones that showed one, tells the
    /// Notifier for a chat, and refreshes the bell. <paramref name="messageId"/>: only while the toast still shows that message.
    internal static void StageClose(IPopDbContext db, IReadOnlyCollection<Guid> users, string tag, Guid source, bool messageId = false)
    {
        if (users.Count > 0) PushQueue.Add(db, "close", source, users, messageId ? "message" : null, title: tag);
    }
}

/// The same for chat, whose rows are keyed differently (one history row per conversation, a mention row per person).
public static class ChatNotificationCleanup
{
    /// The message was deleted: its mention and emergency rows, and the conversation row of everyone for whom it is the last one.
    public static async Task StageMessageDeletedAsync(IPopDbContext db, ChatMessage message, CancellationToken ct)
    {
        if (message.Type == "system") return;
        var (id, room, sender, at) = (message.Id, $"/chat/{message.RoomId}", message.SenderId, message.CreatedAt);
        var reply = $"{room}?jump={id}";
        var (mention, emergency) = ($"chat-mention-{id:N}", $"chat-emergency-{id:N}");
        var rows = await db.NotificationRequests.Include(r => r.Deliveries.Where(d => d.Needs != null && d.NeedsResolvedAt == null)).Where(r => r.Client.ClientId == ChatHistoryNotifications.ClientSlug
                && (r.IdempotencyKey.StartsWith(mention) || r.IdempotencyKey == emergency
                    // UpsertAsync stamps the message's own time on the copy.
                    || (r.EventType == ChatHistoryNotifications.EventType && r.TargetUrl == room && r.ActorUserId == sender && r.Deliveries.Any(d => d.DeliveredAt == at))
                    // A held thread reply links to its newest reply.
                    || (r.EventType == ChatHistoryNotifications.EventType && r.TargetUrl == reply)))
            .ToListAsync(ct);
        NotificationCleanup.StageDeletedText(rows);
        if (rows.Count == 0 && at < DateTime.UtcNow - NotificationCleanup.ToastLife) return;
        var members = await db.ChatRoomMembers.AsNoTracking().Where(m => m.RoomId == message.RoomId && m.LeftAt == null && m.UserId != sender)
            .Select(m => m.UserId).ToListAsync(ct);
        NotificationCleanup.StageClose(db, members, $"chat:{message.RoomId}", id, messageId: true);
        if (message.Type == "emergency") NotificationCleanup.StageClose(db, members, $"emergency:{id:N}", id);
    }

    /// The person was removed from the chat or left it.
    public static Task StageRoomLeftAsync(IPopDbContext db, Guid roomId, Guid userId, CancellationToken ct) =>
        TargetNotifications.StageRemoveForUserAsync(db, userId, "chat.", $"/chat/{roomId}", ct);

    /// For a notification written at the same moment: the message was deleted or the person left while it was being made.
    public static async Task RecheckAsync(IPopDbContext db, Guid messageId, IReadOnlyCollection<Guid> recipients, CancellationToken ct)
    {
        var message = await db.ChatMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, ct);
        if (message is null) return;
        var here = await db.ChatRoomMembers.AsNoTracking().Where(m => m.RoomId == message.RoomId && m.LeftAt == null && recipients.Contains(m.UserId))
            .Select(m => m.UserId).ToListAsync(ct);
        var left = recipients.Except(here).ToList();
        if (!message.IsDeleted && left.Count == 0) return;
        if (message.IsDeleted) await StageMessageDeletedAsync(db, message, ct);
        foreach (var user in left) await StageRoomLeftAsync(db, message.RoomId, user, ct);
        await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
    }
}
