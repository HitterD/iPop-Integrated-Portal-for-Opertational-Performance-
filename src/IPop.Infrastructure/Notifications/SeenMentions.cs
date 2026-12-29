using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

/// Reading the chat does not mark an @mention's own line as read (that is for the list), but it is no news any more: not in the
/// 08:00/13:00 summary, and no pushHeld in the inbox, which the Notifier counts a delayed summary from.
public static class SeenMentions
{
    /// Which of these chat.mention lines (whose, and their link) the person has seen, by the rule of ChatMentionNeeds: in its
    /// thread, or by the room's read position.
    public static async Task<HashSet<(Guid User, string? Url)>> AmongAsync(IPopDbContext db, IReadOnlyCollection<(Guid User, string? Url)> mentions, CancellationToken ct)
    {
        var byMessage = mentions.Select(m => (m.User, m.Url, Message: PushDispatcher.JumpOf(m.Url))).Where(m => m.Message is not null).ToList();
        if (byMessage.Count == 0) return [];
        var messages = byMessage.Select(m => m.Message!.Value).Distinct().ToList();
        var people = byMessage.Select(m => m.User).Distinct().ToList();
        var seen = (await db.ChatMentions.AsNoTracking()
            .Where(m => messages.Contains(m.MessageId) && people.Contains(m.UserId) && (m.ReadAt != null
                || db.ChatRoomUserSettings.Any(s => s.UserId == m.UserId && s.RoomId == m.Message.RoomId && s.LastReadMessageAt >= m.Message.CreatedAt)))
            .Select(m => new { m.UserId, m.MessageId }).ToListAsync(ct)).Select(m => (m.UserId, m.MessageId)).ToHashSet();
        return byMessage.Where(m => seen.Contains((m.User, m.Message!.Value))).Select(m => (m.User, m.Url)).ToHashSet();
    }
}
