using IPop.Application.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Chat;

/// "Needs action" of an @mention ends once no mention of the room is unread. Unread: not seen in its thread
/// (ChatMention.ReadAt) and newer than the room's read position (LastReadMessageAt); mentions of the last 7 days, own
/// and deleted messages left out. Read receipts play no part. Call it after the read is saved.
public static class ChatMentionNeeds
{
    /// The person saw this thread up to <paramref name="upTo"/> (or replied there): its mentions of them up to then are
    /// read. The room's read position does not move, so main-room messages stay unread. True when the line of a held-back reply
    /// (ThreadReplyNotifications) became read: the bell has to look again.
    public static async Task<bool> MarkThreadReadAsync(IPopDbContext db, INotificationNeeds? needs, Guid userId, Guid roomId, Guid parentId, DateTime upTo, ILogger? log)
    {
        var line = false;
        try
        {
            var now = DateTime.UtcNow;
            await db.ChatMentions.Where(m => m.UserId == userId && m.ReadAt == null && m.Message.ThreadParentId == parentId && m.Message.CreatedAt <= upTo)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.ReadAt, now), CancellationToken.None);
            line = await IPop.Infrastructure.Notifications.ThreadReplyNotifications.MarkThreadReadAsync(db, userId, parentId, upTo, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log?.LogWarning("Thread mentions of room {RoomId} were not marked read: {Failure}", roomId, ChatLogText.Failure(ex));
            return line;
        }
        await ResolveIfReadAsync(db, needs, userId, roomId, log);
        return line;
    }

    public static async Task ResolveIfReadAsync(IPopDbContext db, INotificationNeeds? needs, Guid userId, Guid roomId, ILogger? log)
    {
        if (needs is null || roomId == Guid.Empty) return;
        try
        {
            // Never the request's token: the read is already saved.
            var since = await db.ChatRoomUserSettings.AsNoTracking().Where(s => s.UserId == userId && s.RoomId == roomId)
                .Select(s => s.LastReadMessageAt).FirstOrDefaultAsync(CancellationToken.None);
            var oldest = DateTime.UtcNow - NotificationRules.MentionFor;
            var waiting = await db.ChatMentions.AsNoTracking().AnyAsync(m => m.UserId == userId && m.Message.RoomId == roomId
                && m.Message.SenderId != userId && !m.Message.IsDeleted && m.CreatedAt >= oldest && m.ReadAt == null && (since == null || m.Message.CreatedAt > since), CancellationToken.None);
            if (waiting) return;
            await needs.ResolveAsync([userId], NotificationTargetKey.For("chat", roomId), NotificationNeed.Reply, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log?.LogWarning("Mention needs of room {RoomId} were not resolved: {Failure}", roomId, ChatLogText.Failure(ex));
        }
    }
}
