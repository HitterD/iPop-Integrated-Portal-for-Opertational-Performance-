using IPop.Application.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Chat;

/// <summary>
/// Bridges IChatNotifier to SignalR IHubContext&lt;ChatHub&gt; — same pattern as PresenceBroadcaster.
/// All notifications route through SignalR groups (pattern: "chat:{roomId}") or user connections.
/// Cross-node delivery is handled by the Redis backplane configured on the SignalR pipeline.
/// </summary>
public sealed class ChatNotifier(IHubContext<ChatHub> hub, IPopDbContext db,
    IPop.Infrastructure.Notifications.Push.PushQueue? push = null, ILogger<ChatNotifier>? log = null,
    Microsoft.Extensions.Options.IOptions<ChatPrivacyOptions>? privacy = null) : IChatNotifier
{
    private static string Group(Guid roomId) => $"chat:{roomId}";

    // One payload goes to every member of a room, so it can hold nobody's NIK (the same office rule as the REST filter; there is no "caller").
    // Chat:HideNik=false is the emergency way back for an older client that still reads them.
    private bool Hide => privacy?.Value.HideNik ?? true;

    /// EVERY payload of this class goes through here (fail closed): a type that reaches a NIK field without a rule in ChatNikRedaction is never sent.
    /// In production the event is logged and dropped (the change that caused it is already saved: the request must not fail for it); with
    /// ChatPrivacyOptions.StrictRedaction (tests/CI) it throws, so a new hub DTO with a NIK fails the build (ChatNotifierNikTests drives every IChatNotifier method).
    internal Task Send(IClientProxy target, string evt, object payload, CancellationToken ct)
    {
        if (Hide)
        {
            var safe = IPop.Api.Endpoints.ChatNikRedaction.Apply(payload, null, null);
            if (safe is null)
            {
                var why = $"Realtime payload {payload.GetType().FullName} for '{evt}' reaches a NIK field but has no rule in ChatNikRedaction";
                if (privacy?.Value.StrictRedaction == true) throw new InvalidOperationException(why + ".");
                log?.LogError("{Why}: the event was dropped. Add a rule for it.", why);
                return Task.CompletedTask;
            }
            payload = safe;
        }
        return target.SendAsync(evt, payload, ct);
    }

    public async Task NotifyNewMessageAsync(Guid roomId, MessageDto message, CancellationToken ct)
    {
        // Windows toast for the other members: a durable intent (message reference only), written
        // before the realtime fan-out; recipients, preferences and preview are resolved by the push worker.
        // The message is already committed: an enqueue failure must not turn a sent message into a
        // client-side "failed" (and a duplicate resend), so it is logged instead of thrown.
        // The caller's token is deliberately ignored: once the message is saved, the sender closing
        // the tab or dropping the request must not cancel the toast intent or the room fan-out.
        if (push is not null)
        {
            // A replayed send (client retry) calls this again: an intent that already exists means the first fan-out ran.
            try
            {
                if (!await db.PushJobs.AnyAsync(j => j.Kind == "chat" && j.RefId == message.Id, CancellationToken.None))
                    await push.EnqueueAsync(db, "chat", message.Id, CancellationToken.None);
                else push.Notify();   // normally saved together with the message: only wake the worker, or it waits for its timer
            }
            catch (Exception ex)
            {
                log?.LogError("Chat push intent for message {MessageId} was not saved ({Error}).", message.Id, ex.GetType().Name);
            }
        }
        // Thread replies have their own event: clients drop newMessage carrying a ThreadParentId.
        var evt = message.ThreadParentId is null ? "newMessage" : "threadReply";
        // A backplane (Redis) hiccup must not report a saved message as failed either; clients
        // that missed the fan-out catch up on reconnect/refresh.
        try { await Send(hub.Clients.Group(Group(roomId)), evt, message, CancellationToken.None); }
        catch (Exception ex) when (!(privacy?.Value.StrictRedaction == true && ex is InvalidOperationException))
        {
            log?.LogError("Realtime fan-out of message {MessageId} failed ({Error}).", message.Id, ex.GetType().Name);
        }
    }

    public Task NotifyMessageEditedAsync(Guid roomId, MessageDto message, CancellationToken ct)
        => Send(hub.Clients.Group(Group(roomId)), "messageEdited", message, ct);

    public Task NotifyMessageDeletedAsync(Guid roomId, Guid messageId, string replacement, CancellationToken ct)
        => Send(hub.Clients.Group(Group(roomId)), "messageDeleted", new DeletedDto(messageId, replacement), ct);

    public Task NotifyReactionAsync(Guid roomId, Guid messageId, ReactionDto reaction, CancellationToken ct)
        => Send(hub.Clients.Group(Group(roomId)), "reactionChanged", reaction, ct);

    public async Task NotifySeenUpdateAsync(Guid roomId, Guid messageId, SeenByDto reader, CancellationToken ct)
    {
        // The sender is never one of their own message's readers (legacy rows may say otherwise).
        var senderId = await db.ChatMessages.Where(m => m.Id == messageId).Select(m => m.SenderId).FirstOrDefaultAsync(ct);
        var totalRead = await db.ChatReadReceipts.CountAsync(r => r.MessageId == messageId && r.ReadAt != null && r.UserId != senderId, ct);
        var totalMembers = await db.ChatRoomMembers.CountAsync(m => m.RoomId == roomId && m.LeftAt == null, ct);
        var dto = new SeenUpdateDto(messageId, reader, totalRead, totalMembers);
        await Send(hub.Clients.Group(Group(roomId)), "seenUpdate", dto, ct);
    }

    public Task NotifyTypingAsync(Guid roomId, Guid userId, string userNik, string displayName, bool isTyping, string? excludingConnectionId, CancellationToken ct)
    {
        // Exclude the typing caller so their own name never echoes back — "is typing" is only for others.
        var clients = excludingConnectionId is null
            ? hub.Clients.Group(Group(roomId))
            : hub.Clients.GroupExcept(Group(roomId), excludingConnectionId);
        return Send(clients, isTyping ? "typingStarted" : "typingStopped", new TypingDto(roomId, userNik, displayName, isTyping, userId), ct);
    }

    public Task NotifyMemberChangeAsync(Guid roomId, MemberChangeDto change, CancellationToken ct)
        => Send(hub.Clients.Group(Group(roomId)), "memberChanged", change, ct);

    public Task NotifyPinnedChangeAsync(Guid roomId, PinnedChangeDto change, CancellationToken ct)
        => Send(hub.Clients.Group(Group(roomId)), "pinnedChanged", change, ct);

    public Task NotifyDeliveryAsync(Guid userId, Guid messageId, CancellationToken ct)
        => Send(hub.Clients.User(userId.ToString()), "deliveryUpdate", messageId, ct);

    public async Task NotifyRemovedAsync(Guid removedUserId, Guid roomId, CancellationToken ct)
    {
        // Unsubscribe server-side first: a removed member must stop receiving the room's live events
        // whether or not their client honours "removedFromRoom".
        await RemoveLocalConnectionsAsync(hub, removedUserId, roomId, ct);
        // Other API replicas hold other sockets of this user: tell them to do the same.
        if (ChatRemovalBus.Publish is { } publish) await publish(removedUserId, roomId);
        await Send(hub.Clients.User(removedUserId.ToString()), "removedFromRoom", roomId, ct);
    }

    /// Pulls this process's sockets of the user out of the room group.
    internal static Task RemoveLocalConnectionsAsync(IHubContext<ChatHub> hub, Guid userId, Guid roomId, CancellationToken ct)
        => Task.WhenAll(ChatConnections.Of(userId).Select(c => hub.Groups.RemoveFromGroupAsync(c, Group(roomId), ct)));

    public Task NotifyAddedAsync(IEnumerable<Guid> userIds, Guid roomId, CancellationToken ct)
        => Send(hub.Clients.Users(userIds.Select(u => u.ToString()).ToList()), "addedToRoom", roomId, ct);

    public Task NotifyRoomUpdatedAsync(Guid roomId, RoomUpdateDto update, CancellationToken ct)
        => Send(hub.Clients.Group(Group(roomId)), "roomUpdated", update, ct);

    public Task NotifyThreadReplyAsync(Guid roomId, MessageDto reply, CancellationToken ct)
        => Send(hub.Clients.Group(Group(roomId)), "threadReply", reply, ct);
}
