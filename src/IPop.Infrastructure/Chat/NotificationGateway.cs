using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Infrastructure.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Chat;

/// <summary>
/// Chat mention → Intelligent Notification Gateway bridge.
/// Writes a NotificationRequest + Delivery row (EventType "chat.mention") so the
/// admin console, DLQ, and per-user inbox see it. Also broadcasts via SignalR
/// for the live badge/inbox update.
/// </summary>
public sealed class NotificationGateway(
    ILogger<NotificationGateway> logger,
    IPopDbContext db,
    INotificationRealtimeBroadcaster broadcaster,
    IPop.Infrastructure.Notifications.Push.PushQueue? push = null,
    NotificationOptions? options = null) : INotificationGateway
{
    private const string ChatClientId = "chat"; // well-known internal client for chat-originated notifications

    public async Task SendMentionNotificationAsync(Guid recipientId, string senderName, string roomName, string preview, bool isHighPriority, CancellationToken ct, Guid? messageId = null, Guid? roomId = null, Guid? senderId = null)
    {
        preview = MeetingLinkMask.Hide(preview);   // the row, the hub and the push job all use it
        // Ids only: the server log is readable outside iPop and outlives a deleted message.
        logger.LogInformation("Mention notification: message {MessageId}, room {RoomId}, recipient {RecipientId}", messageId, roomId, recipientId);

        var now = DateTime.UtcNow;

        // Ensure a lightweight "chat" gateway client row exists for attribution in admin views.
        var client = await db.NotificationGatewayClients.FirstOrDefaultAsync(c => c.ClientId == ChatClientId, ct);
        if (client is null)
        {
            client = new NotificationGatewayClient
            {
                Id = Guid.NewGuid(),
                ClientId = ChatClientId,
                SecretHash = GatewayModules.InternalSecret, // not used for auth; internal path
                AllowedIps = null,
                AllowedEventTypes = "chat.mention,chat.emergency",
                RateLimitPerSecond = 0,
                MaxRecipients = 10000,
                IsActive = true,
                CreatedAt = now
            };
            db.NotificationGatewayClients.Add(client);
            await db.SaveChangesAsync(ct);
        }

        // By id: DMs have no name and group names repeat, so a name lookup linked the wrong room (or none).
        roomId ??= (await db.ChatRooms.AsNoTracking().FirstOrDefaultAsync(r => r.Name == roomName, ct))?.Id;
        var targetUrl = roomId is { } rid ? $"/chat/{rid}" : "/chat";
        // ?jump= makes the chat page scroll to the message itself, not just open the room.
        if (roomId != null && messageId is { } mid) targetUrl += $"?jump={mid}";

        // A retry after a half-finished attempt must not notify the same mention twice.
        var idempotencyKey = messageId is { } m2 ? $"chat-mention-{m2:N}-{recipientId:N}" : $"chat-mention-{Guid.NewGuid():N}";
        if (messageId is not null && await db.NotificationRequests.AsNoTracking().AnyAsync(r => r.IdempotencyKey == idempotencyKey, ct))
            return;

        var request = new NotificationRequest
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            IdempotencyKey = idempotencyKey,
            Priority = isHighPriority ? "high" : "normal",
            EventType = "chat.mention",
            Title = NotificationText.Title($"Mention in {roomName}"),   // a DM's is the sender's name
            Body = preview,
            TargetUrl = targetUrl,
            ActorUserId = senderId,
            Status = "delivered",
            AcceptedAt = now,
            DeliveredAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.NotificationRequests.Add(request);

        var delivery = new NotificationDelivery
        {
            Id = Guid.NewGuid(),
            RequestId = request.Id,
            UserId = recipientId,
            Status = "delivered",
            Channel = "signalr",
            AttemptCount = 1,
            DeliveredAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };

        NotificationFocus.Stamp(request, delivery, now);
        // The push worker drops the push during quiet hours or Busy: the 08:00/13:00 summary counts it. The live one goes out as always.
        delivery.QuietReason = NotificationQuiet.PushOnly((await NotificationQuiet.ReasonsAsync(db, [recipientId],
            new QuietFacts(request.EventType, targetUrl, request.Priority, 0, senderId, _ => delivery.Level, BusyMutes: true),
            options ?? NotificationOptions.Default, now, ct)).GetValueOrDefault(recipientId));
        db.NotificationDeliveries.Add(delivery);

        // Windows toast intent, saved atomically with the notification. Room mute/archive was checked
        // by the caller; quiet hours and a muted "chat" type are applied by the push worker (and again on retry).
        if (push is not null)
            IPop.Infrastructure.Notifications.Push.PushQueue.Add(db, "notif", request.Id, [recipientId], "chat.mention", request.Priority,
                $"{senderName} mentioned you · {roomName}");

        await db.SaveChangesAsync(ct);
        await NotificationGroupActions.BringBackAsync(db, [recipientId], delivery.TargetKey, request.Id, logger, ct);
        push?.Notify();

        // Push to the recipient's live connections so badge + inbox react immediately.
        try
        {
            var state = new NotificationDeliveryState(
                request.Id,
                recipientId,
                delivery.Status,
                delivery.Channel,
                delivery.AttemptCount,
                delivery.DeliveredAt,
                delivery.ReadAt,
                delivery.AcknowledgedAt,
                request.Title,
                request.Body,
                request.EventType,
                request.Priority,
                targetUrl,
                senderId).WithFocus(delivery, request);
            if ((await NotificationQuiet.HidesContentAsync(db, [recipientId], isChat: false, options ?? NotificationOptions.Default, ct)).Count > 0) state = state with { HideContent = true };

            await broadcaster.BroadcastAsync(new[] { state }, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to broadcast mention notification (non-fatal)");
        }
    }

    public async Task SendEmergencyNotificationAsync(IReadOnlyList<Guid> recipientIds, string senderName, string roomName, string content, CancellationToken ct, Guid? roomId = null, Guid? senderId = null, Guid? messageId = null)
    {
        content = MeetingLinkMask.Hide(content);
        // Ids only, as above. A count, not a list: an emergency can go to thousands (the delivery rows say who).
        logger.LogWarning("Emergency notification: message {MessageId}, room {RoomId}, {Count} recipient(s)", messageId, roomId, recipientIds.Count);

        var now = DateTime.UtcNow;

        var client = await db.NotificationGatewayClients.FirstOrDefaultAsync(c => c.ClientId == ChatClientId, ct);
        if (client is null)
        {
            client = new NotificationGatewayClient
            {
                Id = Guid.NewGuid(),
                ClientId = ChatClientId,
                SecretHash = GatewayModules.InternalSecret,
                AllowedIps = null,
                AllowedEventTypes = "chat.mention,chat.emergency",
                RateLimitPerSecond = 0,
                MaxRecipients = 10000,
                IsActive = true,
                CreatedAt = now
            };
            db.NotificationGatewayClients.Add(client);
            await db.SaveChangesAsync(ct);
        }

        roomId ??= await db.ChatRooms.AsNoTracking().Where(r => r.Name == roomName).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
        var targetUrl = roomId is { } rid ? $"/chat/{rid}" : "/chat";

        var request = new NotificationRequest
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            IdempotencyKey = $"chat-emergency-{messageId ?? Guid.NewGuid():N}",
            Priority = "high",
            EventType = "chat.emergency",
            Title = NotificationText.Title($"EMERGENCY in {roomName}"),
            Body = content,
            TargetUrl = targetUrl,
            ActorUserId = senderId,
            Status = "delivered",
            AcceptedAt = now,
            DeliveredAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.NotificationRequests.Add(request);

        var deliveries = recipientIds.Select(uid => new NotificationDelivery
        {
            Id = Guid.NewGuid(),
            RequestId = request.Id,
            UserId = uid,
            Status = "delivered",
            Channel = "signalr",
            AttemptCount = 1,
            DeliveredAt = now,
            CreatedAt = now,
            UpdatedAt = now
        }).ToList();

        foreach (var d in deliveries) NotificationFocus.Stamp(request, d, now);
        db.NotificationDeliveries.AddRange(deliveries);
        // This is the in-app alert (bell row + banner). The Windows toast comes from the chat
        // message's own push job, which already ignores mutes for emergencies; queueing one here
        // too would toast every recipient twice.
        await db.SaveChangesAsync(ct);
        await NotificationGroupActions.BringBackAsync(db, recipientIds, NotificationTargetKey.Of(targetUrl), request.Id, logger, ct);

        try
        {
            var states = deliveries.Select(d => new NotificationDeliveryState(
                request.Id, d.UserId, d.Status, d.Channel, d.AttemptCount, d.DeliveredAt, d.ReadAt, d.AcknowledgedAt,
                request.Title, request.Body, request.EventType, request.Priority, targetUrl, senderId).WithFocus(d, request)).ToList();

            await broadcaster.BroadcastAsync(states, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to broadcast emergency (non-fatal)");
        }
    }
}
