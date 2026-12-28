using System.Collections.Concurrent;
using IPop.Application.Chat;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Chat;

/// <summary>
/// Chat real-time hub. Group name pattern: "chat:{roomId}".
/// Handles messaging, typing indicators, delivery/read receipts.
/// </summary>
public class ChatHub(IChatService chatService, IChatNotifier notifier, IPopDbContext db, IPermissionEvaluator perms, IRealtime realtime,
    IPop.Infrastructure.Notifications.Push.IDesktopToastSink? desktop = null, ILogger<ChatHub>? log = null,
    IPop.Application.Notifications.INotificationNeeds? needs = null) : Hub
{
    // Typing state: roomId → { userId → lastTypingBroadcast }
    private static readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, DateTime>> TypingState = new();

    // ──────────────────────────────────────────────────────────────────────────
    // Connection lifecycle
    // ──────────────────────────────────────────────────────────────────────────

    public override async Task OnConnectedAsync()
    {
        var userId = GetUserId();
        if (userId is null) { Context.Abort(); return; }
        ChatConnections.Add(userId.Value, Context.ConnectionId);

        // Auto-join all rooms the user is currently a member of
        var roomIds = await db.ChatRoomMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId.Value && m.LeftAt == null)
            .Select(m => m.RoomId)
            .ToListAsync(Context.ConnectionAborted);

        await Task.WhenAll(roomIds.Select(roomId =>
            Groups.AddToGroupAsync(Context.ConnectionId, $"chat:{roomId}", Context.ConnectionAborted)));

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        // SignalR handles group cleanup automatically on disconnect
        if (GetUserId() is { } userId) ChatConnections.Remove(userId, Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Room subscription (JoinRoom / LeaveRoom)
    // ──────────────────────────────────────────────────────────────────────────

    public async Task JoinRoom(Guid roomId)
    {
        var userId = GetUserId();
        if (userId is null) return;

        // Verify membership before subscribing
        var isMember = await db.ChatRoomMembers
            .AsNoTracking()
            .AnyAsync(m => m.RoomId == roomId && m.UserId == userId.Value && m.LeftAt == null, Context.ConnectionAborted);

        if (!isMember) return;

        await Groups.AddToGroupAsync(Context.ConnectionId, $"chat:{roomId}", Context.ConnectionAborted);
    }

    public Task LeaveRoom(Guid roomId)
        => Groups.RemoveFromGroupAsync(Context.ConnectionId, $"chat:{roomId}", Context.ConnectionAborted);

    // ──────────────────────────────────────────────────────────────────────────
    // Messaging (Task 8.2)
    // ──────────────────────────────────────────────────────────────────────────

    /// Returns the outcome on every path, echoing RoomId + IdempotencyKey, so the client settles
    /// exactly the message it sent (never "the oldest pending one").
    public async Task<SendMessageResultDto> SendMessage(SendMessageHubRequest request)
    {
        if (request is null) return new SendMessageResultDto(false, Guid.Empty, Guid.Empty, Error: "content_required");
        SendMessageResultDto Fail(string code) => new(false, request.RoomId, request.IdempotencyKey, Error: code);

        var userId = GetUserId();
        var nik = GetNik();
        if (userId is null || nik is null) return Fail("unauthorized");
        if (!await perms.IsAllowedAsync(userId.Value, "chat.send", null, Context.ConnectionAborted))
            return Fail("forbidden");

        if (request.Content is null || (string.IsNullOrWhiteSpace(request.Content) && (request.AttachmentIds is null || request.AttachmentIds.Count == 0)))
            return Fail("content_required");
        if (request.Content.Length > 4000) return Fail("payload_too_large");

        // Rate limit: 30 messages per 60-second sliding window (Req 30.6)
        if (!ChatSendLimiter.TryAcquire(nik)) return Fail("rate_limited");

        var req = new SendMessageRequest(request.RoomId, request.Content, request.IdempotencyKey, request.ReplyToId, request.Type, request.AttachmentIds, request.LinkPreviewOff);
        var result = await chatService.SendMessageAsync(userId.Value, req, Context.ConnectionAborted);

        if (!result.Success) return Fail(result.Error ?? "unknown");

        // ACK to sender with server timestamp (older clients still read this event)
        var ack = new MessageAckDto(result.Message!.Id, result.Message.CreatedAt, request.IdempotencyKey);
        await Clients.Caller.SendAsync("messageAck", ack);

        // Realtime is at-least-once: a durable push intent says nothing about whether the room received its event.
        // Re-offer replayed messages too; clients deduplicate newMessage by its stable message ID. The notifier
        // reuses the existing push intent, so this does not create a second durable notification.
        await notifier.NotifyNewMessageAsync(request.RoomId, result.Message, CancellationToken.None);

        return new SendMessageResultDto(true, request.RoomId, request.IdempotencyKey, result.Message.Id, result.Message.CreatedAt);
    }

    public async Task EditMessage(Guid messageId, string newContent)
    {
        var userId = GetUserId();
        if (userId is null) return;
        if (!await perms.IsAllowedAsync(userId.Value, "chat.send", null, Context.ConnectionAborted))
        {
            await Clients.Caller.SendAsync("error", new { code = "forbidden" });
            return;
        }
        if (newContent is null)
        {
            await Clients.Caller.SendAsync("error", new { code = "content_required" });
            return;
        }

        var result = await chatService.EditMessageAsync(userId.Value, messageId, newContent, Context.ConnectionAborted);
        if (!result.Success)
        {
            await Clients.Caller.SendAsync("error", new { code = result.Error });
            return;
        }

        // Broadcast edit to room group
        await notifier.NotifyMessageEditedAsync(result.Message!.RoomId, result.Message, Context.ConnectionAborted);
    }

    public async Task DeleteMessage(Guid messageId)
    {
        var userId = GetUserId();
        if (userId is null) return;

        // Look up message to determine room and actor's role
        var message = await db.ChatMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, Context.ConnectionAborted);
        if (message is null)
        {
            await Clients.Caller.SendAsync("error", new { code = "message_not_found" });
            return;
        }

        var isAdmin = await IPop.Api.Endpoints.ChatEndpoints.DeleteAuthorityAsync(db, perms, userId.Value, message.RoomId, Context.ConnectionAborted);
        if (isAdmin is null)
        {
            await Clients.Caller.SendAsync("error", new { code = "forbidden" });
            return;
        }

        var result = await chatService.DeleteMessageAsync(userId.Value, messageId, isAdmin.Value, Context.ConnectionAborted);
        if (!result.Success)
        {
            await Clients.Caller.SendAsync("error", new { code = result.Error });
            return;
        }

        var replacement = result.Message!.DeletedByType == "admin"
            ? "This message was deleted by an admin"
            : "This message was deleted";

        await notifier.NotifyMessageDeletedAsync(result.Message.RoomId, messageId, replacement, Context.ConnectionAborted);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Status / Receipts (Task 8.2)
    // ──────────────────────────────────────────────────────────────────────────

    public async Task DeliveryConfirm(Guid messageId)
    {
        var userId = GetUserId();
        if (userId is null) return;

        // Non-members (e.g. kicked) record nothing and must not ping the sender.
        if (!await chatService.RecordDeliveryAsync(userId.Value, messageId, Context.ConnectionAborted)) return;
        // Already delivered to this user (another tab or a reconnect confirmed it): the sender knows.
        if (chatService is IPop.Infrastructure.Chat.ChatService { LastReceiptChanged: false }) return;

        // Notify original sender of delivery
        var senderId = await db.ChatMessages.AsNoTracking()
            .Where(m => m.Id == messageId)
            .Select(m => m.SenderId)
            .FirstOrDefaultAsync(Context.ConnectionAborted);

        if (senderId != Guid.Empty)
            await notifier.NotifyDeliveryAsync(senderId, messageId, Context.ConnectionAborted);
    }

    public Task MarkDelivered(Guid messageId) => DeliveryConfirm(messageId);

    public async Task MarkRead(Guid messageId)
    {
        var userId = GetUserId();
        if (userId is null) return;

        if (!await chatService.RecordReadAsync(userId.Value, messageId, Context.ConnectionAborted)) return;
        var readAdvanced = chatService is IPop.Infrastructure.Chat.ChatService { LastReadAdvanced: true };
        var receiptsChanged = chatService is not IPop.Infrastructure.Chat.ChatService { LastReceiptChanged: false };

        // The reader's own Notifier closes this room's popup/toast. Only when the read position really moved, and sent
        // regardless of the reader's read-receipt setting (it goes to the reader alone, not to the room). Fire-and-forget.
        // Not the connection's token: the read is saved, and a tab closing now must not leave the mention waiting.
        var read = await db.ChatMessages.AsNoTracking().Where(m => m.Id == messageId).Select(m => new { m.RoomId, m.CreatedAt }).FirstOrDefaultAsync(CancellationToken.None);
        var readRoom = read?.RoomId ?? Guid.Empty;
        if (readAdvanced) _ = ChatReadSignal.Send(desktop, log, userId.Value, readRoom);
        // Mentions the reader has now passed no longer wait for a reply (also with read receipts off, and on a re-read).
        await IPop.Infrastructure.Chat.ChatMentionNeeds.ResolveIfReadAsync(db, needs, userId.Value, readRoom, log);

        // The reader's tabs clear this room's unread badge. Nothing moved = nothing to clear.
        if (readAdvanced && read is not null && GetNik() is { } nik)
            await realtime.ToUserAsync(nik, RealtimeEvents.ChatRoomRead, new RealtimeArgs(read.RoomId, read.CreatedAt), Context.ConnectionAborted);

        // The room's history row on /notifications and in the Notifier follows the chat: read here = read there.
        if (readRoom != Guid.Empty && await IPop.Infrastructure.Notifications.ChatHistoryNotifications.SyncAfterReadAsync(db, userId.Value, readRoom, Context.ConnectionAborted)
            && GetNik() is { } nik2)
            await realtime.ToUserAsync(nik2, RealtimeEvents.NotificationsChanged, ct: Context.ConnectionAborted);

        // Build reader info for seen update notification
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId.Value, Context.ConnectionAborted);
        var roomId = await db.ChatMessages.AsNoTracking()
            .Where(m => m.Id == messageId)
            .Select(m => m.RoomId)
            .FirstOrDefaultAsync(Context.ConnectionAborted);

        // Re-reading what was already read changes no counts: the room is not told again (one MarkRead used to
        // broadcast seenUpdate to every member, who each then re-fetched read counts).
        if (receiptsChanged && user is not null && roomId != Guid.Empty)
        {
            var receipt = await db.ChatReadReceipts.AsNoTracking()
                .FirstOrDefaultAsync(r => r.MessageId == messageId && r.UserId == userId.Value, Context.ConnectionAborted);
            var reader = new SeenByDto(userId.Value, user.Name, user.PhotoPath, receipt?.DeliveredAt, receipt?.ReadAt);
            // A reader with read receipts off must not reveal that they read: no seenUpdate at all.
            if (receipt?.ReadAt is not null)
                await notifier.NotifySeenUpdateAsync(roomId, messageId, reader, Context.ConnectionAborted);
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Typing indicators (Task 8.3)
    // ──────────────────────────────────────────────────────────────────────────

    public async Task StartTyping(Guid roomId)
    {
        var userId = GetUserId();
        if (userId is null) return;
        if (!await IsMemberAsync(userId.Value, roomId)) return;

        // Debounce: max one broadcast per 3s per user per room (Req 21.3)
        var roomTyping = TypingState.GetOrAdd(roomId, _ => new ConcurrentDictionary<Guid, DateTime>());
        var now = DateTime.UtcNow;

        // Opportunistic eviction: drop stale typing entries >60s
        foreach (var kv in roomTyping)
            if ((now - kv.Value).TotalSeconds > 60)
                roomTyping.TryRemove(kv.Key, out _);

        if (roomTyping.TryGetValue(userId.Value, out var lastBroadcast) && (now - lastBroadcast).TotalSeconds < 3)
            return;

        roomTyping[userId.Value] = now;

        var displayName = await GetDisplayNameAsync(userId.Value);
        await notifier.NotifyTypingAsync(roomId, userId.Value, GetNik() ?? "", displayName, true, Context.ConnectionId, Context.ConnectionAborted);
    }

    public async Task StopTyping(Guid roomId)
    {
        var userId = GetUserId();
        if (userId is null) return;
        if (!await IsMemberAsync(userId.Value, roomId)) return;

        if (TypingState.TryGetValue(roomId, out var roomTyping))
        {
            roomTyping.TryRemove(userId.Value, out _);
            if (roomTyping.IsEmpty)
                TypingState.TryRemove(roomId, out _);
        }

        var displayName = await GetDisplayNameAsync(userId.Value);
        await notifier.NotifyTypingAsync(roomId, userId.Value, GetNik() ?? "", displayName, false, Context.ConnectionId, Context.ConnectionAborted);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Helpers
    // ──────────────────────────────────────────────────────────────────────────

    private Task<bool> IsMemberAsync(Guid userId, Guid roomId) =>
        db.ChatRoomMembers.AsNoTracking()
            .AnyAsync(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null, Context.ConnectionAborted);

    private Guid? GetUserId()
    {
        var sub = Context.User?.FindFirst("sub")?.Value
            ?? Context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(sub, out var id) ? id : null;
    }

    private string? GetNik() => Context.User?.FindFirst("nik")?.Value;

    /// The typing indicator's name. Never falls back to the NIK (office rule): an unknown user is "Someone".
    private async Task<string> GetDisplayNameAsync(Guid userId)
    {
        var name = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.Name)
            .FirstOrDefaultAsync(Context.ConnectionAborted);
        return name ?? "Someone";
    }
}
