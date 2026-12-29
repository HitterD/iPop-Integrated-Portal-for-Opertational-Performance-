using System.Collections.Concurrent;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications;

/// Thread replies whose toast was held back (quiet hours, Busy, Important only): one line per thread and person, so the
/// 08:00/13:00 summary counts them and the list shows what it counted. A reply that did pop up gets no line, as always; an
/// @mention has its own. Never broadcast as a new notification, like the conversation row.
public static class ThreadReplyNotifications
{
    public sealed record Reply(Guid Id, Guid RoomId, Guid ParentId, Guid SenderId, DateTime At);

    private const string Prefix = "chat-thread-";
    public static string KeyOf(Guid parentId, Guid userId) => $"{Prefix}{parentId:N}-{userId:N}";

    /// Threads read a moment ago. The open thread can report "read" before the push worker has written the line. In memory: with a
    /// second API, or after a restart in that moment, such a reply is counted although it was read, nothing worse.
    private static readonly ConcurrentDictionary<(Guid User, Guid Parent), (DateTime UpTo, DateTime Noted)> JustRead = new();
    private static readonly TimeSpan Remember = TimeSpan.FromMinutes(30);

    /// <paramref name="quiet"/> = who got no toast, and why. Returns whose line changed.
    public static async Task<List<Guid>> HoldAsync(IPopDbContext db, Reply reply, string title, string body,
        IReadOnlyDictionary<Guid, string> quiet, CancellationToken ct, ILogger? log = null)
    {
        var changed = new List<Guid>();
        var held = quiet.Where(q => NotificationQuiet.InSummary.Contains(q.Value)).ToList();
        if (held.Count == 0) return changed;
        var people = held.Select(h => h.Key).ToList();
        // Same rule as for a mention in a thread: the room was read past it.
        var read = (await db.ChatRoomUserSettings.AsNoTracking().Where(s => s.RoomId == reply.RoomId && people.Contains(s.UserId) && s.LastReadMessageAt >= reply.At)
            .Select(s => s.UserId).ToListAsync(ct)).ToHashSet();
        var client = await ChatHistoryNotifications.EnsureClientAsync(db, ct);
        foreach (var (user, reason) in held)
        {
            if (read.Contains(user) || WasJustRead(user, reply)) continue;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (await SaveAsync(db, client.Id, user, reason, reply, title, body, ct) is not { } row) break;
                    await NotificationGroupActions.BringBackAsync(db, [user], NotificationTargetKey.For("chat", reply.RoomId), row, log, ct);
                    changed.Add(user);
                    // Read while the line was being written: whoever is second sees the other.
                    if (WasJustRead(user, reply)) await MarkReadAsync(db, user, reply.ParentId, reply.At, ct);
                    break;
                }
                catch (DbUpdateException) when (attempt == 0) { ChatHistoryNotifications.DetachRows(db); }   // written by another worker at this moment
            }
        }
        return changed;
    }

    /// The line's id; null when it already is about this reply or a newer one.
    private static async Task<Guid?> SaveAsync(IPopDbContext db, Guid clientId, Guid user, string reason, Reply reply, string title, string body, CancellationToken ct)
    {
        var (key, now) = (KeyOf(reply.ParentId, user), DateTime.UtcNow);
        var row = await db.NotificationRequests.FirstOrDefaultAsync(r => r.ClientId == clientId && r.IdempotencyKey == key, ct);
        var copy = row is null ? null : await db.NotificationDeliveries.FirstOrDefaultAsync(d => d.RequestId == row.Id && d.UserId == user, ct);
        if (copy?.DeliveredAt >= reply.At) return null;
        if (row is null)
            db.NotificationRequests.Add(row = new NotificationRequest
            {
                Id = Guid.NewGuid(), ClientId = clientId, IdempotencyKey = key, Priority = "normal", EventType = ChatHistoryNotifications.EventType, Title = "", Body = "",
                Status = NotificationStatus.Delivered, AcceptedAt = now, CreatedAt = now,
            });
        (row.Title, row.Body, row.TargetUrl) = (NotificationText.Cut(title, 150), body.Length > 500 ? body[..500] : body, $"/chat/{reply.RoomId}?jump={reply.Id}");
        (row.ActorUserId, row.DeliveredAt, row.UpdatedAt) = (reply.SenderId, now, now);
        if (copy is null)
        {
            copy = new NotificationDelivery { Id = Guid.NewGuid(), RequestId = row.Id, UserId = user, Status = NotificationStatus.Delivered, Channel = NotificationChannel.Push, AttemptCount = 1, CreatedAt = now };
            NotificationFocus.Stamp(row, copy, now);
            db.NotificationDeliveries.Add(copy);
        }
        copy.Status = NotificationStatus.Delivered;
        (copy.ReadAt, copy.AcknowledgedAt, copy.DoneAt) = (null, null, null);
        (copy.DeliveredAt, copy.UpdatedAt, copy.QuietReason) = (reply.At, now, reason);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    private static bool WasJustRead(Guid user, Reply reply) => JustRead.TryGetValue((user, reply.ParentId), out var r) && r.UpTo >= reply.At;

    /// The person saw this thread up to <paramref name="upTo"/>, or replied there. True when its line became read.
    public static async Task<bool> MarkThreadReadAsync(IPopDbContext db, Guid user, Guid parentId, DateTime upTo, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (JustRead.Count > 5000)
            foreach (var old in JustRead.Where(r => r.Value.Noted < now - Remember)) JustRead.TryRemove(old);
        JustRead.AddOrUpdate((user, parentId), (upTo, now), (_, r) => (r.UpTo > upTo ? r.UpTo : upTo, now));
        return await MarkReadAsync(db, user, parentId, upTo, ct);
    }

    private static async Task<bool> MarkReadAsync(IPopDbContext db, Guid user, Guid parentId, DateTime upTo, CancellationToken ct)
    {
        var key = KeyOf(parentId, user);
        return await ReadAsync(db.NotificationDeliveries.Where(d => d.UserId == user && d.Request.IdempotencyKey == key && d.DeliveredAt <= upTo), ct);
    }

    /// The room was read past these replies.
    public static Task<bool> MarkRoomReadAsync(IPopDbContext db, Guid user, Guid roomId, DateTime upTo, CancellationToken ct)
    {
        var target = NotificationTargetKey.For("chat", roomId);
        return ReadAsync(db.NotificationDeliveries.Where(d => d.UserId == user && d.TargetKey == target && d.Request.IdempotencyKey.StartsWith(Prefix) && d.DeliveredAt <= upTo), ct);
    }

    private static async Task<bool> ReadAsync(IQueryable<NotificationDelivery> rows, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return await rows.Where(NotificationViews.Unread).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, NotificationStatus.Read)
            .SetProperty(d => d.ReadAt, now).SetProperty(d => d.UpdatedAt, now), ct) > 0;
    }
}
