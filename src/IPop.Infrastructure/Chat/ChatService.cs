using IPop.Application.Chat;
using IPop.Application.Chat.Mentions;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Chat;

public sealed partial class ChatService : IChatService
{
    private readonly IPopDbContext db;
    private readonly INotificationGatewayService? notificationGateway;
    private readonly ICalendarLeaveService? leave;
    private readonly ILogger<ChatService>? log;
    private readonly ChatFileCache? files;

    public ChatService(IPopDbContext db, INotificationGatewayService? notificationGateway = null, ICalendarLeaveService? leave = null,
        ILogger<ChatService>? log = null, ChatFileCache? files = null)
    {
        this.db = db;
        this.notificationGateway = notificationGateway;
        this.leave = leave;
        this.log = log;
        this.files = files;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Interface explicit mapping
    // ──────────────────────────────────────────────────────────────────────────

    Task<RoomSettingsResultDto> IChatService.UpdateGroupIdentityAsync(Guid actorId, Guid roomId, string name, string? description, string? avatarColor, CancellationToken ct)
        => UpdateGroupIdentityAsyncImpl(actorId, roomId, name, description, avatarColor, ct);

    Task<RoomSettingsResultDto> IChatService.SetGroupAvatarAsync(Guid actorId, Guid roomId, string? avatarUrl, CancellationToken ct)
        => SetGroupAvatarAsyncImpl(actorId, roomId, avatarUrl, ct);

    Task<PagedResult<MembershipAuditDto>> IChatService.GetMembershipAuditAsync(Guid callerId, Guid roomId, int page, int pageSize, CancellationToken ct)
        => GetMembershipAuditAsyncImpl(callerId, roomId, page, pageSize, ct);

    Task<SeenListDto> IChatService.GetSeenDetailAsync(Guid callerId, Guid messageId, CancellationToken ct)
        => GetSeenDetailAsyncImpl(callerId, messageId, ct);

    Task<RoomSettingsResultDto> IChatService.PinRoomAsync(Guid userId, Guid roomId, CancellationToken ct)
        => PinRoomAsyncImpl(userId, roomId, ct);

    Task<RoomSettingsResultDto> IChatService.UnpinRoomAsync(Guid userId, Guid roomId, CancellationToken ct)
        => UnpinRoomAsyncImpl(userId, roomId, ct);

    Task<PagedResult<RoomListDto>> IChatService.GetArchivedRoomsAsync(Guid userId, int page, int pageSize, CancellationToken ct)
        => GetArchivedRoomsAsyncImpl(userId, page, pageSize, ct);

    Task<SavedResultDto> IChatService.SaveMessageAsync(Guid userId, Guid messageId, CancellationToken ct)
        => SaveMessageAsync(userId, messageId, ct);

    Task<SavedResultDto> IChatService.UnsaveMessageAsync(Guid userId, Guid messageId, CancellationToken ct)
        => UnsaveMessageAsync(userId, messageId, ct);

    Task<IReadOnlyList<SavedMessageDto>> IChatService.GetSavedMessagesAsync(Guid userId, CancellationToken ct, int skip, int take)
        => GetSavedMessagesAsync(userId, ct, skip, take);

    // ──────────────────────────────────────────────────────────────────────────
    // Private Helpers
    // ──────────────────────────────────────────────────────────────────────────

    private MessageDto MapToMessageDto(ChatMessage m, Guid currentUserId,
        IReadOnlyDictionary<Guid, MentionInfo>? mentionInfo = null,
        PollBatch? polls = null)
    {
        var content = m.IsDeleted
            ? m.DeletedByType == "admin"
                ? "This message was deleted by an admin"
                : "This message was deleted"
            : PollBatch.Content(polls, m);

        ReplyPreviewDto? replyPreview = null;
        if (m.ReplyTo is not null)
        {
            var replyAttMime = m.ReplyTo.IsDeleted ? null : m.ReplyTo.Attachments?.FirstOrDefault()?.MimeType;
            var replyAttCount = m.ReplyTo.IsDeleted ? 0 : m.ReplyTo.Attachments?.Count ?? 0;
            var previewContent = ReplyQuote.Text(m.ReplyTo.Type, m.ReplyTo.Content, m.ReplyTo.IsDeleted,
                attachmentMime: replyAttMime, attachmentCount: replyAttCount);
            replyPreview = new ReplyPreviewDto(m.ReplyTo.Sender?.Name ?? "Unknown", previewContent);
        }

        var reactions = m.Reactions?
            .GroupBy(r => r.Emoji)
            .Select(g => new ReactionGroupDto(
                g.Key,
                g.Count(),
                g.Any(r => r.UserId == currentUserId)
            ))
            .ToList() as IReadOnlyList<ReactionGroupDto> ?? [];

        // A deleted message carries no files: ids and thumbnail links would still let members fetch them.
        var attachments = m.IsDeleted ? [] : m.Attachments?
            .Select(a => new AttachmentDto(
                a.Id,
                a.FileName,
                a.FileSize,
                a.MimeType,
                a.ThumbnailPath != null ? $"/api/chat/attachments/{a.Id}/thumbnail" : null,
                a.Width,
                a.Height,
                a.DurationSeconds
            ))
            .ToList() as IReadOnlyList<AttachmentDto> ?? [];

        string? deliveryStatus = null;
        int? groupReadCount = null, groupReadTotal = null;
        if (m.SenderId == currentUserId)
        {
            var receipts = m.ReadReceipts ?? Enumerable.Empty<ChatReadReceipt>();
            var others = receipts.Where(r => r.UserId != currentUserId).ToList();
            var isGroup = m.Room?.Type == "group";
            if (!isGroup)
            {
                if (others.Any(r => r.ReadAt != null))
                    deliveryStatus = "read";
                else if (others.Any(r => r.DeliveredAt != null))
                    deliveryStatus = "delivered";
                else
                    deliveryStatus = "sent";
            }
            else
            {
                var activeOtherMembers = m.Room?.Members?.Count(mem => mem.LeftAt == null && mem.UserId != currentUserId) ?? 0;
                var activeIds = m.Room?.Members?.Where(mem => mem.LeftAt == null && mem.UserId != currentUserId)
                    .Select(mem => mem.UserId).ToHashSet() ?? [];
                var readCount = others.Count(r => r.ReadAt != null && activeIds.Contains(r.UserId));
                groupReadCount = readCount;
                groupReadTotal = activeOtherMembers;
                if (activeOtherMembers > 0 && readCount >= activeOtherMembers)
                    deliveryStatus = "read";
                else if (others.Any(r => r.DeliveredAt != null || r.ReadAt != null))
                    deliveryStatus = "delivered";
                else
                    deliveryStatus = "sent";
            }
        }

        var mentions = MentionInfo.None;
        if (!m.IsDeleted && mentionInfo is not null && mentionInfo.TryGetValue(m.Id, out var mi))
            mentions = mi;

        return new MessageDto(
            m.Id, m.RoomId, m.SenderId,
            m.Sender?.Name ?? "Unknown", m.Sender?.Nik ?? "Unknown",
            m.Type, content, m.CreatedAt, m.EditedAt, m.IsDeleted,
            m.DeletedByType, m.ReplyToId, replyPreview,
            m.ThreadParentId, m.ThreadReplyCount, m.LastThreadReplyAt,
            attachments, reactions,
            mentions.Niks, mentions.All, m.IdempotencyKey,
            deliveryStatus,
            ForwardedFromSenderName: m.ForwardedFromSenderName
                ?? (m.Content.StartsWith("[forwarded]", StringComparison.Ordinal) ? "" : null),
            ReadCount: groupReadCount,
            ReadTotal: groupReadTotal,
            LinkPreviewOff: m.LinkPreviewOff,
            MentionedUserIds: mentions.UserIds);
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "...";

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
        => ex.InnerException?.Message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase) == true
        || ex.InnerException?.Message.Contains("unique constraint", StringComparison.OrdinalIgnoreCase) == true
        || ex.InnerException?.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<string?> GetMemberRoleAsync(Guid userId, Guid roomId, CancellationToken ct)
        => await db.ChatRoomMembers.AsNoTracking()
            .Where(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null)
            .Select(m => m.Role).FirstOrDefaultAsync(ct);

    /// Rooms I deleted for me ("Hapus chat") that have had no message since.
    private IQueryable<Guid> HiddenRoomIds(Guid userId)
        => db.ChatRoomUserSettings
            .Where(s => s.UserId == userId && s.DeletedAt != null && s.Room.LastMessageAt <= s.DeletedAt)
            .Select(s => s.RoomId);

    private Task<bool> IsMemberAsync(Guid userId, Guid roomId, CancellationToken ct)
        => db.ChatRoomMembers.AsNoTracking()
            .AnyAsync(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null, ct);

    private async Task<ChatRoomUserSettings> GetOrCreateSettingsAsync(Guid userId, Guid roomId, CancellationToken ct)
    {
        var local = db.ChatRoomUserSettings.Local.FirstOrDefault(s => s.UserId == userId && s.RoomId == roomId);
        if (local is not null) return local;

        var settings = await db.ChatRoomUserSettings.FirstOrDefaultAsync(s => s.UserId == userId && s.RoomId == roomId, ct);
        if (settings is null)
        {
            settings = new ChatRoomUserSettings { UserId = userId, RoomId = roomId };
            db.ChatRoomUserSettings.Add(settings);
        }
        return settings;
    }

    private async Task<string> GetUserNameAsync(Guid userId, CancellationToken ct)
        => await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? "Unknown";

    private void WriteAudit(Guid roomId, string action, Guid actorId, Guid? targetUserId, string? oldValue, string? newValue, DateTime at)
    {
        db.ChatMembershipAudits.Add(new ChatMembershipAudit
        {
            Id = Guid.NewGuid(), RoomId = roomId, Action = action,
            ActorId = actorId, TargetUserId = targetUserId,
            OldValue = oldValue, NewValue = newValue, CreatedAt = at,
        });
    }

    private async Task<IReadOnlyList<MentionRecipient>> BuildMentionRecipientsAsync(Guid roomId, Guid senderId, string content, CancellationToken ct, Guid? excludeMessageId = null)
    {
        var segs = MentionParser.Parse(content);
        var roomType = await db.ChatRooms.AsNoTracking().Where(r => r.Id == roomId).Select(r => r.Type).FirstOrDefaultAsync(ct) ?? "group";
        var members = await db.ChatRoomMembers.AsNoTracking().Where(m => m.RoomId == roomId).ToListAsync(ct);
        // Someone who left and came back has a row per stay: one entry per person, active when any row is.
        var dict = members.GroupBy(m => m.UserId).ToDictionary(g => g.Key, g => g.Any(m => m.LeftAt == null));
        // @all: active members, unless switched off for members, and capped per person per group (see ChatService.MentionAll.cs).
        // Only asked when the text actually has one: no extra queries for ordinary messages.
        var mayAll = segs.Any(s => s is MentionSegment.All) && await MayMentionAllAsync(roomId, senderId, roomType, excludeMessageId, ct);
        return MentionResolver.Resolve(new MentionResolutionInput(senderId, roomType, segs, dict, mayAll));
    }

    /// Mention facts for a batch of messages in ONE query (no N+1): the NIKs and user ids mentioned
    /// directly, and whether the message fanned out via @all. Feeds MessageDto so the
    /// client can ring "mentions me" bubbles.
    private async Task<Dictionary<Guid, MentionInfo>> LoadMentionInfoAsync(
        IReadOnlyCollection<Guid> messageIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, MentionInfo>();
        if (messageIds.Count == 0) return result;
        var rows = await db.ChatMentions.AsNoTracking()
            .Where(cm => messageIds.Contains(cm.MessageId))
            .Select(cm => new { cm.MessageId, cm.UserId, cm.User.Nik, cm.IsAllMention })
            .ToListAsync(ct);
        foreach (var g in rows.GroupBy(r => r.MessageId))
        {
            var direct = g.Where(r => !r.IsAllMention).ToList();
            result[g.Key] = new MentionInfo(
                direct.Select(r => r.Nik).Distinct().ToList(),
                direct.Select(r => r.UserId).Distinct().ToList(),
                g.Any(r => r.IsAllMention));
        }
        return result;
    }

    private async Task<List<MessageDto>> MapWithMentionsAsync(IReadOnlyList<ChatMessage> messages, Guid currentUserId, CancellationToken ct)
    {
        var info = await LoadMentionInfoAsync(messages.Select(m => m.Id).ToList(), ct);
        var polls = await PollBatch.BuildAsync(db, messages, ct);
        return messages.Select(m => MapToMessageDto(m, currentUserId, info, polls)).ToList();
    }

    private async Task<MessageDto> MapWithMentionsAsync(ChatMessage message, Guid currentUserId, CancellationToken ct)
        => MapToMessageDto(message, currentUserId, await LoadMentionInfoAsync([message.Id], ct), await PollBatch.BuildAsync(db, [message], ct));

    /// One message without the mention lookup (forward, thread reply, emergency, delete): still maps poll voters to ids.
    private async Task<MessageDto> MapOneAsync(ChatMessage message, Guid currentUserId, CancellationToken ct)
        => MapToMessageDto(message, currentUserId, polls: await PollBatch.BuildAsync(db, [message], ct));

    private async Task<string?> ValidateProjectTaskMentionsAsync(Guid senderId, string content, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;

        var segs = MentionParser.Parse(content);
        var projectIds = new HashSet<Guid>();
        var taskIds = new HashSet<Guid>();

        foreach (var s in segs)
        {
            if (s is MentionSegment.Project p) projectIds.Add(p.ProjectId);
            else if (s is MentionSegment.Task t) taskIds.Add(t.TaskId);
        }

        if (projectIds.Count == 0 && taskIds.Count == 0) return null;

        if (taskIds.Count > 0)
        {
            var taskProjectIds = await db.ProjectTasks.AsNoTracking()
                .Where(t => taskIds.Contains(t.Id))
                .Select(t => t.ProjectId)
                .Distinct()
                .ToListAsync(ct);

            foreach (var pid in taskProjectIds)
                if (pid != Guid.Empty) projectIds.Add(pid);
        }

        if (projectIds.Count == 0) return null;

        var memberOf = await db.ProjectMembers.AsNoTracking()
            .Where(m => m.UserId == senderId && projectIds.Contains(m.ProjectId))
            .Select(m => m.ProjectId)
            .ToHashSetAsync(ct);

        foreach (var pid in projectIds)
        {
            if (!memberOf.Contains(pid))
                return "not_project_member";
        }

        return null;
    }

    /// Always the third argument of ILike with EscapeLikePattern: without it EF sends ESCAPE '', the \ is then ordinary text and
    /// a search for %, _ or \ is wrong.
    private const string LikeEscape = @"\";

    private static string EscapeLikePattern(string query)
        => $"%{query.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_")}%";
}
