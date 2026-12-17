using IPop.Application.Chat;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Chat;

public sealed partial class ChatService
{
    // ──────────────────────────────────────────────────────────────────────────
    // Thread operations
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<MessageResultDto> SendThreadReplyAsync(Guid senderId, Guid parentMessageId, SendMessageRequest req, CancellationToken ct)
    {
        if (req.Content is null)
            return new MessageResultDto(false, null, "content_required");
        if (string.IsNullOrWhiteSpace(req.Content) && (req.AttachmentIds is null || req.AttachmentIds.Count == 0))
            return new MessageResultDto(false, null, "content_required");
        if (req.Content.Length > 4000)
            return new MessageResultDto(false, null, "content_too_long");

        var parent = await db.ChatMessages
            .FirstOrDefaultAsync(m => m.Id == parentMessageId, ct);

        if (parent is null)
            return new MessageResultDto(false, null, "message_not_found");

        var isMember = await db.ChatRoomMembers
            .AnyAsync(m => m.RoomId == parent.RoomId && m.UserId == senderId && m.LeftAt == null, ct);

        if (!isMember)
            return new MessageResultDto(false, null, "room_not_found");
        if (await IsBlockedInDmAsync(parent.RoomId, senderId, ct))
            return new MessageResultDto(false, null, "blocked");
        if (!ChatLimits.SenderTypes.Contains(req.Type ?? "text"))
            return new MessageResultDto(false, null, "invalid_type");
        if (!PollVotes.IsValidNew(req.Content))
            return new MessageResultDto(false, null, "invalid_poll");

        var threadProjErr = await ValidateProjectTaskMentionsAsync(senderId, req.Content, ct);
        if (threadProjErr != null)
            return new MessageResultDto(false, null, threadProjErr);

        if (parent.ThreadReplyCount >= ChatLimits.ThreadReplies)
            return new MessageResultDto(false, null, "thread_full");

        if (req.ReplyToId is not null)
        {
            var replyOk2 = await db.ChatMessages.AsNoTracking().AnyAsync(m => m.Id == req.ReplyToId.Value && m.RoomId == parent.RoomId && !m.IsDeleted, ct);
            if (!replyOk2) return new MessageResultDto(false, null, "message_not_found");
        }

        var existing = await db.ChatMessages
            .Include(m => m.Sender)
            .Include(m => m.Attachments)
            .Include(m => m.Reactions)
            .Include(m => m.ReadReceipts)
            .Include(m => m.ReplyTo)
                .ThenInclude(r => r!.Sender)
            .Include(m => m.ReplyTo)
                .ThenInclude(r => r!.Attachments)
            .FirstOrDefaultAsync(m => m.RoomId == parent.RoomId && m.IdempotencyKey == req.IdempotencyKey, ct);

        if (existing is not null)
        {
            if (existing.Content == req.Content)
                return new MessageResultDto(true, await MapOneAsync(existing, senderId, ct), null, Replayed: true);
            else
                return new MessageResultDto(false, null, "idempotency_conflict");
        }

        List<ChatAttachment>? orphans = null;
        if (req.AttachmentIds is { Count: > 0 })
        {
            var roomD = parent.RoomId.ToString("D"); var roomN = parent.RoomId.ToString("N");
            orphans = await db.ChatAttachments
                .Where(a => req.AttachmentIds.Contains(a.Id) && a.MessageId == null
                    // Only files uploaded into this room: an id from another room must not be pulled in.
                    && (a.SynologyPath.Contains(roomD) || a.SynologyPath.Contains(roomN)))
                .ToListAsync(ct);
        }

        if (string.IsNullOrWhiteSpace(req.Content) && (orphans is null || orphans.Count == 0))
            return new MessageResultDto(false, null, "content_required");

        var now = DateTime.UtcNow;
        var reply = new ChatMessage
        {
            Id = Guid.NewGuid(),
            RoomId = parent.RoomId,
            SenderId = senderId,
            Type = req.Type ?? "text",
            Content = req.Content,
            IdempotencyKey = req.IdempotencyKey,
            ReplyToId = req.ReplyToId,
            ThreadParentId = parentMessageId,
            LinkPreviewOff = req.LinkPreviewOff,
            CreatedAt = now
        };

        db.ChatMessages.Add(reply);

        // "@Budi" in a thread is a mention like anywhere else: bell row, marker and toast.
        foreach (var r in await BuildMentionRecipientsAsync(parent.RoomId, senderId, req.Content, ct))
            db.ChatMentions.Add(new ChatMention
            {
                Id = Guid.NewGuid(), MessageId = reply.Id, UserId = r.UserId,
                IsAllMention = r.ViaAllOnly, CreatedAt = now,
                SuppressNotification = r.SuppressNotification
            });

        if (orphans is { Count: > 0 })
        {
            foreach (var a in orphans)
                a.MessageId = reply.Id;
        }

        // The reply and its durable push intent must commit together, just like a top-level message.
        IPop.Infrastructure.Notifications.Push.PushQueue.Add(db, "chat", reply.Id);
        await db.SaveChangesAsync(ct);
        // Atomic in SQL: two replies at once (or a stale tracked parent) must not overwrite each other's count.
        await db.ChatMessages.Where(m => m.Id == parent.Id).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.ThreadReplyCount, m => m.ThreadReplyCount + 1)
            .SetProperty(m => m.LastThreadReplyAt, now), ct);
        if (reply.Type == "sticker") await StickerService.RecordUseAsync(db, senderId, reply.Content, ct);

        var saved = await db.ChatMessages
            .AsNoTracking()
            .Include(m => m.Sender)
            .Include(m => m.Attachments)
            .Include(m => m.Reactions)
            .Include(m => m.ReadReceipts)
            .Include(m => m.ReplyTo)
                .ThenInclude(r => r!.Sender)
            .Include(m => m.ReplyTo)
                .ThenInclude(r => r!.Attachments)
            .FirstAsync(m => m.Id == reply.Id, ct);

        return new MessageResultDto(true, await MapOneAsync(saved, senderId, ct), null);
    }

    public async Task<PagedResult<MessageDto>> GetThreadRepliesAsync(Guid parentMessageId, Guid userId, int page, int pageSize, CancellationToken ct)
    {
        var parent = await db.ChatMessages.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == parentMessageId, ct);

        if (parent is null)
            return new PagedResult<MessageDto>([], 0, page, pageSize);

        var isMember = await db.ChatRoomMembers.AsNoTracking()
            .AnyAsync(m => m.RoomId == parent.RoomId && m.UserId == userId && m.LeftAt == null, ct);
        if (!isMember)
            return new PagedResult<MessageDto>([], 0, page, pageSize);

        var query = db.ChatMessages
            .AsNoTracking()
            .Where(m => m.ThreadParentId == parentMessageId && !m.IsDeleted);

        var totalCount = await query.CountAsync(ct);

        var replies = await query
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Include(m => m.Sender)
            .Include(m => m.Attachments)
            .Include(m => m.Reactions)
            .Include(m => m.ReadReceipts)
            .Include(m => m.ReplyTo)
                .ThenInclude(r => r!.Sender)
            .Include(m => m.ReplyTo)
                .ThenInclude(r => r!.Attachments)
            .ToListAsync(ct);

        var dtos = await MapWithMentionsAsync(replies, userId, ct);
        return new PagedResult<MessageDto>(dtos, totalCount, page, pageSize);
    }
}
