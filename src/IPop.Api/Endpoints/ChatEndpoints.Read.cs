using IPop.Api.Chat;
using IPop.Application.Chat;
using IPop.Application.Realtime;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

public static partial class ChatEndpoints
{
    /// POST /api/chat/rooms/{roomId}/read: "Mark as read" from the Notifier or a native Android notification (no chat hub there).
    /// Same rule as ChatHub.MarkRead on the room's newest message: advances the read position, writes the receipt
    /// when the reader allows it, clears the badge on the reader's other devices and tells the sender.
    /// The reader's own Notifier gets "chatRead" once per real advance (a repeat call moves nothing and sends nothing),
    /// also when the reader has read receipts off: it goes to the reader alone, so it reveals nothing to anyone else.
    internal static async Task<IResult> MarkRoomReadAsync(Guid roomId, HttpContext http, IChatService svc, IChatNotifier notifier,
        IPopDbContext db, IRealtime realtime, CancellationToken ct, IDesktopToastSink? desktop = null, ILogger<ChatHub>? log = null,
        [Microsoft.AspNetCore.Mvc.FromServices] IPop.Application.Notifications.INotificationNeeds? needs = null)
    {
        var userId = await GetUserIdAsync(http, db);
        if (userId is null) return Results.Unauthorized();
        var latest = await db.ChatMessages.AsNoTracking()
            .Where(m => m.RoomId == roomId && m.ThreadParentId == null && !m.IsDeleted)
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => new { m.Id, m.CreatedAt })
            .FirstOrDefaultAsync(ct);
        if (latest is null) return Results.NoContent();
        if (!await svc.RecordReadAsync(userId.Value, latest.Id, ct)) return Results.Forbid();
        var advanced = svc is IPop.Infrastructure.Chat.ChatService { LastReadAdvanced: true };
        if (advanced)
            _ = ChatReadSignal.Send(desktop, log, userId.Value, roomId);
        await IPop.Infrastructure.Chat.ChatMentionNeeds.ResolveIfReadAsync(db, needs, userId.Value, roomId, log);
        // Asked for outside the page, so an open tab may still show a count the server no longer has: then it re-reads the list.
        if (advanced && http.User.FindFirst("nik")?.Value is { Length: > 0 } nik)
            await realtime.ToUserAsync(nik, RealtimeEvents.ChatRoomRead, new RealtimeArgs(roomId, latest.CreatedAt), ct);
        else await RoomsChangedAsync(http, realtime, ct);
        if (await IPop.Infrastructure.Notifications.ChatHistoryNotifications.SyncAfterReadAsync(db, userId.Value, roomId, ct)
            && http.User.FindFirst("nik")?.Value is { } rn)
            await realtime.ToUserAsync(rn, RealtimeEvents.NotificationsChanged, ct: ct);
        if (svc is IPop.Infrastructure.Chat.ChatService { LastReceiptChanged: false }) return Results.NoContent();
        var reader = await db.Users.AsNoTracking().Where(u => u.Id == userId.Value)
            .Select(u => new { u.Name, u.PhotoPath }).FirstOrDefaultAsync(ct);
        var receipt = await db.ChatReadReceipts.AsNoTracking()
            .FirstOrDefaultAsync(r => r.MessageId == latest.Id && r.UserId == userId.Value, ct);
        if (reader is not null && receipt?.ReadAt is not null)
            await notifier.NotifySeenUpdateAsync(roomId, latest.Id,
                new SeenByDto(userId.Value, reader.Name, reader.PhotoPath, receipt?.DeliveredAt, receipt?.ReadAt), ct);
        return Results.NoContent();
    }

    internal sealed record ThreadReadBody(Guid UpTo);

    /// POST /api/chat/messages/{parentId}/thread/read: the page showed this thread up to reply UpTo while attended.
    /// A thread that is not the caller's, or a reply of another thread, answers 404 and changes nothing.
    internal static async Task<IResult> MarkThreadReadAsync(Guid parentId, ThreadReadBody body, HttpContext http, IPopDbContext db, IRealtime realtime,
        [Microsoft.AspNetCore.Mvc.FromServices] IPop.Application.Notifications.INotificationNeeds? needs = null, ILogger<ChatHub>? log = null)
    {
        var userId = await GetUserIdAsync(http, db);
        if (userId is null) return Results.Unauthorized();
        var reply = await db.ChatMessages.AsNoTracking()
            .Where(m => m.Id == body.UpTo && m.ThreadParentId == parentId
                && db.ChatRoomMembers.Any(x => x.RoomId == m.RoomId && x.UserId == userId.Value && x.LeftAt == null))
            .Select(m => new { m.RoomId, m.CreatedAt })
            .FirstOrDefaultAsync(http.RequestAborted);
        if (reply is null) return Results.NotFound();
        if (await IPop.Infrastructure.Chat.ChatMentionNeeds.MarkThreadReadAsync(db, needs, userId.Value, reply.RoomId, parentId, reply.CreatedAt, log)
            && http.User.FindFirst("nik")?.Value is { } nik)
            await realtime.ToUserAsync(nik, RealtimeEvents.NotificationsChanged, ct: CancellationToken.None);
        return Results.NoContent();
    }
}
