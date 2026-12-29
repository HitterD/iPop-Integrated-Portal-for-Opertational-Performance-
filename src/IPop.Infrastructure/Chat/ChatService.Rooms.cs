using IPop.Application.Chat;
using IPop.Application.Chat.Mentions;
using IPop.Core.Entities;
using IPop.Core.Presence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Chat;

public sealed partial class ChatService
{
    // ──────────────────────────────────────────────────────────────────────────
    // Room creation and retrieval
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<ChatRoomDto> CreateDirectRoomAsync(Guid creatorId, Guid recipientId, CancellationToken ct, bool includePosition = false)
    {
        // Fast path: reuse existing DM
        var existing = await FindExistingDmAsync(creatorId, recipientId, ct, includePosition);
        if (existing is not null)
        {
            // Starting a chat with someone again brings a DM deleted for me back into my list.
            var mine = await db.ChatRoomUserSettings.FirstOrDefaultAsync(s => s.UserId == creatorId && s.RoomId == existing.Id, ct);
            if (mine?.DeletedAt is not null) { mine.DeletedAt = null; await db.SaveChangesAsync(ct); }
            return existing;
        }

        // No unique key can stop two DMs for one pair (each new room has fresh ids), and two parallel
        // "start chat" requests both passed the lookup above and split the conversation in two (proven on
        // Postgres 2026-11-22). Serialize creation per pair with a transaction-scoped advisory lock and look again.
        await using var tx = db.Database.IsNpgsql() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        if (tx is not null)
        {
            var (lo, hi) = creatorId.CompareTo(recipientId) < 0 ? (creatorId, recipientId) : (recipientId, creatorId);
            var lockKey = $"ipop-dm-{lo:N}-{hi:N}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))", ct);
            if (await FindExistingDmAsync(creatorId, recipientId, ct) is { } created) { await tx.CommitAsync(ct); return created; }
        }

        var now = DateTime.UtcNow;
        var room = new ChatRoom
        {
            Id = Guid.NewGuid(),
            Type = "dm",
            Name = null,
            IsActive = true,
            CreatedAt = now,
            LastMessageAt = default
        };

        db.ChatRooms.Add(room);
        db.ChatRoomMembers.Add(new ChatRoomMember { Id = Guid.NewGuid(), RoomId = room.Id, UserId = creatorId, Role = "member", JoinedAt = now });
        db.ChatRoomMembers.Add(new ChatRoomMember { Id = Guid.NewGuid(), RoomId = room.Id, UserId = recipientId, Role = "member", JoinedAt = now });

        try
        {
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (tx is null && IsUniqueConstraintViolation(ex))
        {
            // Parallel race: another request created the same DM first — return it
            db.ChangeTracker.Clear();
            var raced = await FindExistingDmAsync(creatorId, recipientId, ct, includePosition);
            if (raced is not null) return raced;
            throw;
        }

        return await GetRoomAsync(room.Id, creatorId, ct, includePosition) ?? throw new InvalidOperationException("Room was just created but could not be loaded.");
    }

    public async Task<ChatRoomDto> CreateGroupRoomAsync(Guid creatorId, CreateGroupRequest req, CancellationToken ct, bool includePosition = false)
    {
        var totalMembers = req.MemberIds.Count + 1; // +1 for creator
        if (totalMembers < 3)
            throw new InvalidOperationException("group_too_small");
        if (totalMembers > 256)
            throw new InvalidOperationException("group_full");

        var now = DateTime.UtcNow;
        var room = new ChatRoom
        {
            Id = Guid.NewGuid(),
            Type = "group",
            Name = req.Name,
            IsActive = true,
            CreatedAt = now,
            LastMessageAt = now
        };

        db.ChatRooms.Add(room);

        // Creator as owner
        db.ChatRoomMembers.Add(new ChatRoomMember
        {
            Id = Guid.NewGuid(),
            RoomId = room.Id,
            UserId = creatorId,
            Role = "owner",
            JoinedAt = now
        });

        // Other members
        foreach (var memberId in req.MemberIds.Distinct())
        {
            if (memberId == creatorId) continue;
            db.ChatRoomMembers.Add(new ChatRoomMember
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                UserId = memberId,
                Role = "member",
                JoinedAt = now
            });
        }

        // System message "Room created"
        db.ChatMessages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            RoomId = room.Id,
            SenderId = creatorId,
            Type = "system",
            Content = "Room created",
            IdempotencyKey = Guid.NewGuid(),
            CreatedAt = now
        });
        WriteAudit(room.Id, "room_created", creatorId, null, null, null, now);

        await db.SaveChangesAsync(ct);

        return await GetRoomAsync(room.Id, creatorId, ct, includePosition) ?? throw new InvalidOperationException("Room was just created but could not be loaded.");
    }

    public async Task<ChatRoomDto?> FindExistingDmAsync(Guid userId1, Guid userId2, CancellationToken ct, bool includePosition = false)
    {
        var roomId = await db.ChatRoomMembers
            .Where(m => m.UserId == userId1 && m.LeftAt == null && m.Room.Type == "dm")
            .Select(m => m.RoomId)
            .Intersect(
                db.ChatRoomMembers
                    .Where(m => m.UserId == userId2 && m.LeftAt == null && m.Room.Type == "dm")
                    .Select(m => m.RoomId)
            )
            .FirstOrDefaultAsync(ct);

        if (roomId == Guid.Empty)
            return null;

        return await GetRoomAsync(roomId, userId1, ct, includePosition);
    }

    public async Task<ChatRoomDto?> GetRoomAsync(Guid roomId, Guid userId, CancellationToken ct, bool includePosition = false)
    {
        var room = await db.ChatRooms
            .AsNoTracking()
            .Where(r => r.Id == roomId)
            .FirstOrDefaultAsync(ct);

        if (room is null) return null;

        // Verify user is a member
        var isMember = await db.ChatRoomMembers
            .AsNoTracking()
            .AnyAsync(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null, ct);

        if (!isMember) return null;

        var now = DateTime.UtcNow;
        var members = await db.ChatRoomMembers
            .AsNoTracking()
            .Where(m => m.RoomId == roomId && m.LeftAt == null)
            .Include(m => m.User)
            .Select(m => new MemberDto(
                m.UserId,
                m.User.Nik,
                m.User.Name,
                m.Role,
                PresenceStatus.ComputeStatus(m.User.PresenceLastSeenAt, m.User.PresenceManualStatus, now, m.User.PresenceIsIdle),
                m.User.PresenceLastBeatAt ?? m.User.PresenceLastSeenAt,
                // Position never leaves the server for a non-admin caller; Department is shared (NewChatPerson).
                includePosition ? ChatJobLine.PickPosition(m.User.Position, m.User.HrisPosition) : null,
                m.User.Department != null ? m.User.Department.Name : null
            ))
            .ToListAsync(ct);
        members = ApplyLeave(members, await ChatLeave.EveryoneAsync(leave, ct));

        var onlineCount = members.Count(m => m.PresenceStatus == "on");

        var currentRole = await db.ChatRoomMembers.AsNoTracking().Where(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null).Select(m => m.Role).FirstOrDefaultAsync(ct);
        var allMembers = await db.ChatRoomMembers.AsNoTracking().Where(m => m.RoomId == roomId).Include(m => m.User).ToListAsync(ct);
        var mentionDir = allMembers.GroupBy(m => m.UserId)   // a row per stay, one entry per person
            .Select(g => new MentionUserDto(g.Key, g.First().User.Nik, g.First().User.Name, g.Any(m => m.LeftAt == null))).ToList();
        var s = await db.ChatRoomUserSettings.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId && x.RoomId == roomId, ct);
        var readReceiptsEnabled = s?.ReadReceiptsEnabled ?? true;
        return new ChatRoomDto(room.Id, room.Type, room.Name, room.Description, members.Count, onlineCount, members, currentRole, mentionDir, readReceiptsEnabled, room.AvatarColor, room.AvatarUrl, room.AllowMemberMentionAll);
    }

    public async Task<PagedResult<RoomListDto>> GetRoomsAsync(Guid userId, RoomTab tab, int page, int pageSize, CancellationToken ct, IReadOnlyCollection<Guid>? only = null)
    {
        var now = DateTime.UtcNow;
        var roomType = tab == RoomTab.Direct ? "dm" : "group";

        // A mute that has ended stays in the row: every reader of IsMuted checks MuteExpiresAt, so reading the list writes nothing.

        // Get room IDs the user is a member of (active)
        var memberRoomIds = db.ChatRoomMembers
            .Where(m => m.UserId == userId && m.LeftAt == null)
            .Select(m => m.RoomId);

        var archivedIds = db.ChatRoomUserSettings
            .Where(s => s.UserId == userId && s.IsArchived)
            .Select(s => s.RoomId);

        var hiddenIds = HiddenRoomIds(userId);

        var baseQuery = db.ChatRooms
            .AsNoTracking()
            .Where(r => memberRoomIds.Contains(r.Id) && r.IsActive && !archivedIds.Contains(r.Id) && !hiddenIds.Contains(r.Id));
        baseQuery = only is null ? baseQuery.Where(r => r.Type == roomType) : baseQuery.Where(r => only.Contains(r.Id));

        var totalCount = await baseQuery.CountAsync(ct);

        var rooms = await (
            from r in baseQuery
            join s in db.ChatRoomUserSettings.AsNoTracking().Where(x => x.UserId == userId) on r.Id equals s.RoomId into sj
            from s in sj.DefaultIfEmpty()
            orderby (s != null && s.IsPinned ? 0 : 1), (s != null ? s.PinOrder : 0), r.LastMessageAt descending
            select new { Room = r, Settings = s }
        )
        .Skip((page - 1) * pageSize)
        .Take(pageSize)
        .ToListAsync(ct);

        var roomIds = rooms.Select(x => x.Room.Id).ToList();

        // Batch: latest message per room. One index look-up (RoomId, CreatedAt) per room: a GroupBy(...).First() here became
        // ROW_NUMBER() over every message these rooms ever had.
        var lastIds = db.ChatRooms.Where(r => roomIds.Contains(r.Id))
            .Select(r => db.ChatMessages.Where(m => m.RoomId == r.Id && m.ThreadParentId == null)
                .OrderByDescending(m => m.CreatedAt).Select(m => (Guid?)m.Id).FirstOrDefault());
        var lastMessages = await db.ChatMessages.AsNoTracking().Where(m => lastIds.Contains(m.Id)).ToListAsync(ct);

        var lastByRoom = lastMessages.ToDictionary(m => m.RoomId);
        var lastSenderIds = lastMessages.Select(m => m.SenderId).Distinct().ToList();
        var lastSenderNames = await db.Users.AsNoTracking().Where(u => lastSenderIds.Contains(u.Id))
            .Select(u => new { u.Id, u.Name }).ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        // Batch: attachment MIME & count for attachment/voice-only last messages
        var attMsgIds = lastMessages
            .Where(m => !m.IsDeleted && (string.IsNullOrWhiteSpace(m.Content) || m.Content.Trim() == "(attachment)" || m.Content.Trim() == "(voice)"))
            .Select(m => m.Id)
            .ToList();
        var attPreviewByMsg = new Dictionary<Guid, (string? Mime, int Count)>();
        if (attMsgIds.Count > 0)
        {
            var attRows = await db.ChatAttachments.AsNoTracking()
                .Where(a => a.MessageId != null && attMsgIds.Contains(a.MessageId.Value))
                .OrderBy(a => a.CreatedAt)
                .Select(a => new { MessageId = a.MessageId!.Value, a.MimeType })
                .ToListAsync(ct);
            foreach (var g in attRows.GroupBy(x => x.MessageId))
                attPreviewByMsg[g.Key] = (g.First().MimeType, g.Count());
        }

        // Batch: unread count per room
        var withReadIds = rooms.Where(x => x.Settings?.LastReadMessageAt != null).Select(x => x.Room.Id).ToList();
        var withoutReadIds = rooms.Where(x => x.Settings?.LastReadMessageAt == null).Select(x => x.Room.Id).ToList();

        var unreadByRoom = new Dictionary<Guid, int>();
        if (withoutReadIds.Count > 0)
        {
            var counts = await db.ChatMessages.AsNoTracking()
                .Where(m => withoutReadIds.Contains(m.RoomId) && m.ThreadParentId == null && m.SenderId != userId && m.Type != "system")
                .GroupBy(m => m.RoomId)
                .Select(g => new { RoomId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.RoomId, x => x.Count, ct);
            foreach (var id in withoutReadIds) unreadByRoom[id] = counts.TryGetValue(id, out var c) ? c : 0;
        }
        if (withReadIds.Count > 0)
        {
            var counts = await (
                from m in db.ChatMessages.AsNoTracking()
                join s in db.ChatRoomUserSettings.Where(x => x.UserId == userId) on m.RoomId equals s.RoomId
                where withReadIds.Contains(m.RoomId) && m.ThreadParentId == null && m.SenderId != userId && m.Type != "system"
                      && s.LastReadMessageAt != null && m.CreatedAt > s.LastReadMessageAt
                group m by m.RoomId into g
                select new { RoomId = g.Key, Count = g.Count() }
            ).ToDictionaryAsync(x => x.RoomId, x => x.Count, ct);
            foreach (var id in withReadIds) unreadByRoom[id] = counts.TryGetValue(id, out var c) ? c : 0;
        }

        // Batch: other member for DM rooms.
        // Projected rather than Include(m => m.User): the room list only needs the partner's
        // name, NIK and presence, but Include pulled every User column (PasswordHash, PhotoPath
        // and the rest) for each room. On a slow link that bloated the result enough to blow
        // the Npgsql read timeout and fail the whole list.
        Dictionary<Guid, (string? Name, string? Nik, DateTime? LastSeen, string? ManualStatus, bool Idle, Guid UserId)> otherByRoom = new();
        var dmIds = rooms.Where(x => x.Room.Type == "dm").Select(x => x.Room.Id).ToList();
        if (dmIds.Count > 0)
        {
            var allOthers = await db.ChatRoomMembers.AsNoTracking()
                .Where(m => dmIds.Contains(m.RoomId) && m.UserId != userId && m.LeftAt == null)
                .Select(m => new
                {
                    m.RoomId,
                    m.UserId,
                    Name = m.User!.Name,
                    Nik = m.User.Nik,
                    m.User.PresenceLastSeenAt,
                    m.User.PresenceManualStatus,
                    m.User.PresenceIsIdle
                })
                .ToListAsync(ct);
            otherByRoom = allOthers
                .GroupBy(x => x.RoomId)
                .ToDictionary(
                    g => g.Key,
                    g => (g.First().Name, (string?)g.First().Nik,
                          (DateTime?)g.First().PresenceLastSeenAt, g.First().PresenceManualStatus, g.First().PresenceIsIdle, g.First().UserId));
        }

        // Batch HasUnreadMention
        var mentionRoomIds = new HashSet<Guid>();
        if (roomIds.Count > 0)
        {
            var mentionCandidates = await (
                from cm in db.ChatMentions.AsNoTracking()
                join m in db.ChatMessages.AsNoTracking() on cm.MessageId equals m.Id
                join s in db.ChatRoomUserSettings.AsNoTracking().Where(x => x.UserId == userId) on m.RoomId equals s.RoomId into sj
                from s in sj.DefaultIfEmpty()
                where cm.UserId == userId
                      && !m.IsDeleted
                      && m.SenderId != userId
                      && roomIds.Contains(m.RoomId)
                      && (s == null || s.LastReadMessageAt == null || m.CreatedAt > s.LastReadMessageAt)
                select m.RoomId
            ).Distinct().ToListAsync(ct);
            foreach (var rid in mentionCandidates) mentionRoomIds.Add(rid);
        }

        var onLeave = otherByRoom.Count > 0 ? await ChatLeave.EveryoneAsync(leave, ct) : null;
        var roomDtos = new List<RoomListDto>();
        foreach (var item in rooms)
        {
            var r = item.Room;
            var s = item.Settings;

            lastByRoom.TryGetValue(r.Id, out var lm);
            attPreviewByMsg.TryGetValue(lm?.Id ?? Guid.Empty, out var attInfo);
            var lastMessagePreview = lm is null ? null
                : RoomPreview.Build(r.Type, lm.Type, lm.Content, lm.IsDeleted,
                    lastSenderNames.GetValueOrDefault(lm.SenderId), lm.SenderId == userId,
                    attachmentMime: attInfo.Mime, attachmentCount: attInfo.Count);
            var unreadCount = unreadByRoom[r.Id];

            string? dmName = null;
            string? dmNik = null;
            Guid? dmUserId = null;
            string? presenceStatus = null;
            string? backOn = null;
            if (r.Type == "dm")
            {
                if (otherByRoom.TryGetValue(r.Id, out var other))
                {
                    dmName = other.Name;
                    dmNik = other.Nik;
                    dmUserId = other.UserId;
                    presenceStatus = PresenceStatus.ComputeStatus(
                        other.LastSeen,
                        other.ManualStatus,
                        now,
                        other.Idle
                    );
                    (presenceStatus, backOn) = ChatLeave.Overlay(presenceStatus, other.UserId, onLeave!);
                }
            }

            var isMuted = s is { IsMuted: true } && (s.MuteExpiresAt is null || s.MuteExpiresAt > now);
            var isPinned = s?.IsPinned ?? false;
            var isArchived = s?.IsArchived ?? false;
            var hasUnreadMention = mentionRoomIds.Contains(r.Id);
            var muteExpires = isMuted ? s!.MuteExpiresAt : null;
            var readReceiptsEnabled = s?.ReadReceiptsEnabled ?? true;

            roomDtos.Add(new RoomListDto(
                r.Id,
                r.Type,
                r.Name,
                dmNik,
                dmName,
                lastMessagePreview,
                lm is null || r.LastMessageAt == default ? null : r.LastMessageAt,
                unreadCount,
                isMuted,
                isArchived,
                isPinned,
                presenceStatus,
                false,
                hasUnreadMention,
                muteExpires,
                readReceiptsEnabled,
                r.AvatarColor,
                r.AvatarUrl,
                backOn,
                dmUserId));
        }

        return new PagedResult<RoomListDto>(roomDtos, totalCount, page, pageSize);
    }

    public async Task<MemberResultDto> AddMemberAsync(Guid actorId, Guid roomId, Guid userId, CancellationToken ct)
    {
        var room = await db.ChatRooms.FirstOrDefaultAsync(r => r.Id == roomId, ct);
        if (room is null)
            return new MemberResultDto(false, "room_not_found");
        if (room.Type != "group")
            return new MemberResultDto(false, "forbidden");

        var actorRole = await GetMemberRoleAsync(actorId, roomId, ct);
        if (actorRole is not ("owner" or "admin"))
            return new MemberResultDto(false, "forbidden");

        var memberCount = await db.ChatRoomMembers
            .CountAsync(m => m.RoomId == roomId && m.LeftAt == null, ct);
        if (memberCount >= 256)
            return new MemberResultDto(false, "group_full");

        var existingMember = await db.ChatRoomMembers
            .FirstOrDefaultAsync(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null, ct);
        if (existingMember is not null)
            return new MemberResultDto(true, null);

        var now2 = DateTime.UtcNow;
        db.ChatRoomMembers.Add(new ChatRoomMember
        {
            Id = Guid.NewGuid(),
            RoomId = roomId,
            UserId = userId,
            Role = "member",
            JoinedAt = now2
        });
        // Unread starts at the moment they join: the history before it is not "new" to them
        // (otherwise someone added to an old group gets a badge of every message ever sent).
        var settings = await db.ChatRoomUserSettings.FirstOrDefaultAsync(x => x.UserId == userId && x.RoomId == roomId, ct);
        if (settings is null)
            db.ChatRoomUserSettings.Add(new ChatRoomUserSettings { UserId = userId, RoomId = roomId, LastReadMessageAt = now2 });
        else if (settings.LastReadMessageAt is null || settings.LastReadMessageAt < now2)
            settings.LastReadMessageAt = now2;

        var actorName = await GetUserNameAsync(actorId, ct);
        var targetName = await GetUserNameAsync(userId, ct);
        db.ChatMessages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            RoomId = roomId,
            SenderId = actorId,
            Type = "system",
            Content = $"{actorName} added {targetName}",
            IdempotencyKey = Guid.NewGuid(),
            CreatedAt = now2
        });
        WriteAudit(roomId, "member_added", actorId, userId, null, null, now2);

        await IPop.Infrastructure.Meetings.GroupEventAccess.StageBackAsync(db, roomId, userId, ct);
        await db.SaveChangesAsync(ct);
        return new MemberResultDto(true, null);
    }

    public async Task<MemberResultDto> RemoveMemberAsync(Guid actorId, Guid roomId, Guid userId, CancellationToken ct)
    {
        if (actorId == userId)
            return new MemberResultDto(false, "forbidden");

        var actorRole = await GetMemberRoleAsync(actorId, roomId, ct);
        if (actorRole is not ("owner" or "admin"))
            return new MemberResultDto(false, "forbidden");

        var target = await db.ChatRoomMembers
            .FirstOrDefaultAsync(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null, ct);
        if (target is null)
            return new MemberResultDto(false, "message_not_found");

        if (actorRole == "admin" && target.Role is "owner" or "admin")
            return new MemberResultDto(false, "forbidden");

        target.LeftAt = DateTime.UtcNow;

        var now2 = DateTime.UtcNow;
        var actorName = await GetUserNameAsync(actorId, ct);
        var targetName = await GetUserNameAsync(userId, ct);
        db.ChatMessages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            RoomId = roomId,
            SenderId = actorId,
            Type = "system",
            Content = $"{actorName} removed {targetName}",
            IdempotencyKey = Guid.NewGuid(),
            CreatedAt = now2
        });
        WriteAudit(roomId, "member_removed", actorId, userId, null, null, now2);

        await IPop.Infrastructure.Notifications.ChatNotificationCleanup.StageRoomLeftAsync(db, roomId, userId, ct);
        await IPop.Infrastructure.Meetings.GroupEventAccess.StageLeftAsync(db, roomId, userId, ct);
        await IPop.Infrastructure.Notifications.TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        await IPop.Infrastructure.Meetings.GroupEventAccess.RecheckLeftAsync(db, roomId, userId, ct);
        await IPop.Infrastructure.Notes.NoteService.ClearRoomNotificationsAsync(db, roomId, [userId], log);
        return new MemberResultDto(true, null);
    }

    public async Task<MemberResultDto> ChangeRoleAsync(Guid actorId, Guid roomId, Guid userId, ChatMemberRole newRole, CancellationToken ct)
    {
        var actorRole = await GetMemberRoleAsync(actorId, roomId, ct);
        if (actorRole != "owner")
            return new MemberResultDto(false, "forbidden");

        if (actorId == userId)
            return new MemberResultDto(false, "forbidden");

        var target = await db.ChatRoomMembers
            .FirstOrDefaultAsync(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null, ct);
        if (target is null)
            return new MemberResultDto(false, "message_not_found");

        var roleStr = newRole switch
        {
            ChatMemberRole.Admin => "admin",
            ChatMemberRole.Member => "member",
            ChatMemberRole.Owner => "owner",
            _ => throw new ArgumentOutOfRangeException(nameof(newRole), newRole, null)
        };
        if (target.Role == roleStr)
            return new MemberResultDto(true, null);
        if (roleStr == "owner")
            return new MemberResultDto(false, "forbidden");

        var oldRole = target.Role;
        target.Role = roleStr;

        var now2 = DateTime.UtcNow;
        var actorName = await GetUserNameAsync(actorId, ct);
        var targetName = await GetUserNameAsync(userId, ct);
        db.ChatMessages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            RoomId = roomId,
            SenderId = actorId,
            Type = "system",
            Content = $"{actorName} changed {targetName}'s role to {roleStr}",
            IdempotencyKey = Guid.NewGuid(),
            CreatedAt = now2
        });
        WriteAudit(roomId, "role_changed", actorId, userId, oldRole, roleStr, now2);

        await db.SaveChangesAsync(ct);
        return new MemberResultDto(true, null);
    }

    public async Task<MemberResultDto> LeaveGroupAsync(Guid userId, Guid roomId, CancellationToken ct)
    {
        var member = await db.ChatRoomMembers
            .FirstOrDefaultAsync(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null, ct);
        if (member is null)
            return new MemberResultDto(false, "room_not_found");

        var now = DateTime.UtcNow;

        ChatRoomMember? transferred = null;
        if (member.Role == "owner")
        {
            var adminCandidates = await db.ChatRoomMembers
                .Where(m => m.RoomId == roomId && m.UserId != userId && m.LeftAt == null && m.Role == "admin")
                .Include(m => m.User)
                .OrderBy(m => m.JoinedAt).ThenBy(m => m.User.Nik)
                .ToListAsync(ct);
            var candidate = adminCandidates.FirstOrDefault();
            if (candidate == null)
            {
                var memberCandidates = await db.ChatRoomMembers
                    .Where(m => m.RoomId == roomId && m.UserId != userId && m.LeftAt == null && m.Role == "member")
                    .Include(m => m.User)
                    .OrderBy(m => m.JoinedAt).ThenBy(m => m.User.Nik)
                    .ToListAsync(ct);
                candidate = memberCandidates.FirstOrDefault();
            }

            if (candidate is null)
            {
                var callerSettings = await GetOrCreateSettingsAsync(userId, roomId, ct);
                callerSettings.IsArchived = true;
                var room = await db.ChatRooms.FindAsync([roomId], ct);
                if (room is not null)
                    room.IsActive = false;
            }
            else
            {
                candidate.Role = "owner";
                transferred = candidate;
            }
        }

        member.LeftAt = now;

        var userName = await GetUserNameAsync(userId, ct);
        db.ChatMessages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            RoomId = roomId,
            SenderId = userId,
            Type = "system",
            Content = $"{userName} left the group",
            IdempotencyKey = Guid.NewGuid(),
            CreatedAt = now
        });
        WriteAudit(roomId, "member_left", userId, userId, null, null, now);
        if (transferred != null)
            WriteAudit(roomId, "ownership_transferred", userId, transferred.UserId, null, null, now);

        await IPop.Infrastructure.Notifications.ChatNotificationCleanup.StageRoomLeftAsync(db, roomId, userId, ct);
        await IPop.Infrastructure.Meetings.GroupEventAccess.StageLeftAsync(db, roomId, userId, ct);
        await IPop.Infrastructure.Notifications.TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        await IPop.Infrastructure.Meetings.GroupEventAccess.RecheckLeftAsync(db, roomId, userId, ct);
        await IPop.Infrastructure.Notes.NoteService.ClearRoomNotificationsAsync(db, roomId, [userId], log);
        return new MemberResultDto(true, null);
    }
}
