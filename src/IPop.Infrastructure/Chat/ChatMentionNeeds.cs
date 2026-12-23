using IPop.Application.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Chat;

/// "Needs action" of an @mention ends once the person's read position has passed every mention of the room: the same
/// "unread mention" the Dashboard's Needs attention shows (message time against LastReadMessageAt, mentions of the last
/// 7 days, own and deleted messages left out). Read receipts play no part. Call it after the read position is saved.
public static class ChatMentionNeeds
{
    public static async Task ResolveIfReadAsync(IPopDbContext db, INotificationNeeds? needs, Guid userId, Guid roomId, ILogger? log)
    {
        if (needs is null || roomId == Guid.Empty) return;
        try
        {
            // Never the request's token: the read is already saved.
            var since = await db.ChatRoomUserSettings.AsNoTracking().Where(s => s.UserId == userId && s.RoomId == roomId)
                .Select(s => s.LastReadMessageAt).FirstOrDefaultAsync(CancellationToken.None);
            if (since is null) return;
            var oldest = DateTime.UtcNow - NotificationRules.MentionFor;
            var waiting = await db.ChatMentions.AsNoTracking().AnyAsync(m => m.UserId == userId && m.Message.RoomId == roomId
                && m.Message.SenderId != userId && !m.Message.IsDeleted && m.CreatedAt >= oldest && m.Message.CreatedAt > since, CancellationToken.None);
            if (waiting) return;
            await needs.ResolveAsync([userId], NotificationTargetKey.For("chat", roomId), NotificationNeed.Reply, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log?.LogWarning("Mention needs of room {RoomId} were not resolved: {Failure}", roomId, ChatLogText.Failure(ex));
        }
    }
}
