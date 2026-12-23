using IPop.Application.Chat;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Chat;

public sealed partial class ChatService
{
    // ──────────────────────────────────────────────────────────────────────────
    // Room Settings, Mute, Archive, Identity
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<RoomSettingsResultDto> MuteRoomAsync(Guid userId, Guid roomId, MuteDuration duration, CancellationToken ct)
    {
        if (!await IsMemberAsync(userId, roomId, ct)) return new RoomSettingsResultDto(false, "forbidden");
        var settings = await GetOrCreateSettingsAsync(userId, roomId, ct);
        settings.IsMuted = true;
        settings.MuteExpiresAt = duration switch
        {
            MuteDuration.OneHour => DateTime.UtcNow.AddHours(1),
            MuteDuration.EightHours => DateTime.UtcNow.AddHours(8),
            MuteDuration.OneWeek => DateTime.UtcNow.AddDays(7),
            MuteDuration.Forever => null,
            _ => null
        };
        await db.SaveChangesAsync(ct);
        return new RoomSettingsResultDto(true, null);
    }

    public async Task<RoomSettingsResultDto> UnmuteRoomAsync(Guid userId, Guid roomId, CancellationToken ct)
    {
        var settings = await db.ChatRoomUserSettings.FirstOrDefaultAsync(s => s.UserId == userId && s.RoomId == roomId, ct);
        if (settings is null) return new RoomSettingsResultDto(true, null);
        settings.IsMuted = false; settings.MuteExpiresAt = null;
        await db.SaveChangesAsync(ct);
        return new RoomSettingsResultDto(true, null);
    }

    public async Task<RoomSettingsResultDto> ArchiveRoomAsync(Guid userId, Guid roomId, CancellationToken ct)
    {
        if (!await IsMemberAsync(userId, roomId, ct)) return new RoomSettingsResultDto(false, "forbidden");
        var settings = await GetOrCreateSettingsAsync(userId, roomId, ct);
        settings.IsArchived = true;
        await db.SaveChangesAsync(ct);
        return new RoomSettingsResultDto(true, null);
    }

    public async Task<RoomSettingsResultDto> UnarchiveRoomAsync(Guid userId, Guid roomId, CancellationToken ct)
    {
        var settings = await db.ChatRoomUserSettings.FirstOrDefaultAsync(s => s.UserId == userId && s.RoomId == roomId, ct);
        if (settings is null) return new RoomSettingsResultDto(true, null);
        settings.IsArchived = false;
        await db.SaveChangesAsync(ct);
        return new RoomSettingsResultDto(true, null);
    }

    public async Task<RoomSettingsResultDto> SetReadReceiptsAsync(Guid userId, Guid roomId, bool enabled, CancellationToken ct)
    {
        if (!await IsMemberAsync(userId, roomId, ct)) return new RoomSettingsResultDto(false, "forbidden");
        var s = await GetOrCreateSettingsAsync(userId, roomId, ct);
        if (s.ReadReceiptsEnabled == enabled) return new RoomSettingsResultDto(true, null);
        s.ReadReceiptsEnabled = enabled;
        await db.SaveChangesAsync(ct);
        return new RoomSettingsResultDto(true, null);
    }

    public async Task<RoomSettingsResultDto> UpdateGroupIdentityAsyncImpl(Guid actorId, Guid roomId, string name, string? description, string? avatarColor, CancellationToken ct)
    {
        var trimmedName = name.Trim();
        var trimmedDesc = description?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > 100) return new RoomSettingsResultDto(false, "invalid_group_name");
        if (trimmedDesc != null && trimmedDesc.Length > 500) return new RoomSettingsResultDto(false, "invalid_group_description");
        // Warna avatar: heksadesimal #RGB/#RRGGBB (opsional; null = palet default dari nama).
        string? trimmedColor = null;
        if (!string.IsNullOrWhiteSpace(avatarColor))
        {
            trimmedColor = avatarColor.Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(trimmedColor, "^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$"))
                return new RoomSettingsResultDto(false, "invalid_avatar_color");
        }
        var room = await db.ChatRooms.FindAsync([roomId], ct);
        if (room is null) return new RoomSettingsResultDto(false, "room_not_found");
        if (room.Type == "dm") return new RoomSettingsResultDto(false, "not_a_group");
        var role = await GetMemberRoleAsync(actorId, roomId, ct);
        if (role is not ("owner" and var _ or "admin")) return new RoomSettingsResultDto(false, "forbidden");
        var changed = room.Name != trimmedName || room.Description != trimmedDesc || room.AvatarColor != trimmedColor;
        room.Name = trimmedName; room.Description = trimmedDesc; room.AvatarColor = trimmedColor;
        if (changed)
        {
            var now = DateTime.UtcNow;
            var actor = await db.Users.FindAsync([actorId], ct);
            db.ChatMessages.Add(new ChatMessage
            {
                Id = Guid.NewGuid(), RoomId = roomId, SenderId = actorId, Type = "system",
                Content = $"{actor?.Name ?? "Admin"} updated the group info", IdempotencyKey = Guid.NewGuid(), CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
        }
        return new RoomSettingsResultDto(true, null);
    }

    public async Task<RoomSettingsResultDto> SetGroupAvatarAsyncImpl(Guid actorId, Guid roomId, string? avatarUrl, CancellationToken ct)
    {
        var room = await db.ChatRooms.FindAsync([roomId], ct);
        if (room is null) return new RoomSettingsResultDto(false, "room_not_found");
        if (room.Type == "dm") return new RoomSettingsResultDto(false, "not_a_group");
        var role = await GetMemberRoleAsync(actorId, roomId, ct);
        if (role is not ("owner" or "admin")) return new RoomSettingsResultDto(false, "forbidden");
        var previous = room.AvatarUrl;
        if (previous == avatarUrl) return new RoomSettingsResultDto(true, null);
        room.AvatarUrl = avatarUrl;
        var actor = await db.Users.FindAsync([actorId], ct);
        db.ChatMessages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(), RoomId = roomId, SenderId = actorId, Type = "system",
            Content = avatarUrl is null ? $"{actor?.Name ?? "Admin"} removed the group photo" : $"{actor?.Name ?? "Admin"} changed the group photo",
            IdempotencyKey = Guid.NewGuid(), CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        // Success carries the replaced URL (if any) so the endpoint can delete the old file.
        return new RoomSettingsResultDto(true, previous);
    }

    public async Task<PagedResult<MembershipAuditDto>> GetMembershipAuditAsyncImpl(Guid callerId, Guid roomId, int page, int pageSize, CancellationToken ct)
    {
        var role = await GetMemberRoleAsync(callerId, roomId, ct);
        if (role is not ("owner" or "admin")) return new PagedResult<MembershipAuditDto>([], 0, page, pageSize);
        if (pageSize <= 0) pageSize = 20; if (pageSize > 100) pageSize = 100;
        var q = db.ChatMembershipAudits.AsNoTracking().Where(a => a.RoomId == roomId).OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id);
        var total = await q.CountAsync(ct);
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize).Include(a => a.Actor).Include(a => a.TargetUser)
            .Select(a => new MembershipAuditDto(a.Id, a.Action, a.Actor.Name, a.TargetUser != null ? a.TargetUser.Name : null, a.OldValue, a.NewValue, a.CreatedAt)).ToListAsync(ct);
        return new PagedResult<MembershipAuditDto>(items, total, page, pageSize);
    }

    public async Task<RoomSettingsResultDto> PinRoomAsyncImpl(Guid userId, Guid roomId, CancellationToken ct)
    {
        if (!await IsMemberAsync(userId, roomId, ct)) return new RoomSettingsResultDto(false, "forbidden");
        var s = await GetOrCreateSettingsAsync(userId, roomId, ct);
        if (s.IsPinned) return new RoomSettingsResultDto(true, null);
        var pinnedCount = await db.ChatRoomUserSettings.CountAsync(x => x.UserId == userId && x.IsPinned, ct);
        if (pinnedCount >= ChatLimits.PinnedRoomsPerUser) return new RoomSettingsResultDto(false, "pin_limit_reached");
        s.IsPinned = true; await db.SaveChangesAsync(ct); return new RoomSettingsResultDto(true, null);
    }

    public async Task<RoomSettingsResultDto> UnpinRoomAsyncImpl(Guid userId, Guid roomId, CancellationToken ct)
    {
        var s = await db.ChatRoomUserSettings.FirstOrDefaultAsync(x => x.UserId == userId && x.RoomId == roomId, ct);
        if (s is null || !s.IsPinned) return new RoomSettingsResultDto(true, null);
        s.IsPinned = false; await db.SaveChangesAsync(ct); return new RoomSettingsResultDto(true, null);
    }

    public async Task<PagedResult<RoomListDto>> GetArchivedRoomsAsyncImpl(Guid userId, int page, int pageSize, CancellationToken ct)
    {
        var archivedIds = db.ChatRoomUserSettings.Where(s => s.UserId == userId && s.IsArchived).Select(s => s.RoomId);
        var q = db.ChatRooms.AsNoTracking().Where(r => archivedIds.Contains(r.Id) && r.IsActive);
        var total = await q.CountAsync(ct);
        var rooms = await q.OrderByDescending(r => r.LastMessageAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var dtos = rooms.Select(r => new RoomListDto(r.Id, r.Type, r.Name, null, null, null, r.LastMessageAt == default ? null : r.LastMessageAt, 0, false, true, true, null, false, false, null, true, r.AvatarColor, r.AvatarUrl)).ToList();
        return new PagedResult<RoomListDto>(dtos, total, page, pageSize);
    }

    public async Task<RoomSettingsResultDto> ClearRoomHistoryAsync(Guid userId, Guid roomId, CancellationToken ct)
    {
        if (!await IsMemberAsync(userId, roomId, ct)) return new RoomSettingsResultDto(false, "forbidden");
        var settings = await GetOrCreateSettingsAsync(userId, roomId, ct);
        settings.ClearedAt = DateTime.UtcNow;
        settings.LastReadMessageAt = settings.ClearedAt;
        await db.SaveChangesAsync(ct);
        return new RoomSettingsResultDto(true, null);
    }

    public async Task<RoomSettingsResultDto> DeleteRoomForMeAsync(Guid userId, Guid roomId, CancellationToken ct)
    {
        if (!await IsMemberAsync(userId, roomId, ct)) return new RoomSettingsResultDto(false, "forbidden");
        var settings = await GetOrCreateSettingsAsync(userId, roomId, ct);
        var now = DateTime.UtcNow;
        settings.ClearedAt = now;
        settings.LastReadMessageAt = now;
        settings.DeletedAt = now;
        settings.IsArchived = false;
        settings.IsPinned = false;
        await db.SaveChangesAsync(ct);
        return new RoomSettingsResultDto(true, null);
    }

    public async Task<DeleteRoomResultDto> DeleteGroupForEveryoneAsync(Guid userId, Guid roomId, string? confirmName, CancellationToken ct)
    {
        static DeleteRoomResultDto Fail(string error) => new(false, error, [], []);

        var room = await db.ChatRooms.AsNoTracking().FirstOrDefaultAsync(r => r.Id == roomId, ct);
        if (room is null) return Fail("room_not_found");
        if (room.Type != "group") return Fail("not_a_group");
        if (await GetMemberRoleAsync(userId, roomId, ct) is not ("owner" or "admin")) return Fail("forbidden");
        // A project's room lives and dies with the project.
        if (await db.ProjectRooms.AnyAsync(p => p.RoomId == roomId, ct)) return Fail("project_room");
        if (!string.Equals(confirmName?.Trim(), room.Name?.Trim(), StringComparison.OrdinalIgnoreCase))
            return Fail("name_mismatch");

        var memberIds = await db.ChatRoomMembers.AsNoTracking()
            .Where(m => m.RoomId == roomId && m.LeftAt == null).Select(m => m.UserId).ToListAsync(ct);

        // Forwarded messages copy the attachment row but share the stored file, so a file is only
        // removed when no attachment outside this room still points at it.
        var files = await db.ChatAttachments.AsNoTracking()
            .Where(a => a.Message.RoomId == roomId)
            .Select(a => new { a.SynologyServer, a.SynologyPath, a.ThumbnailPath }).ToListAsync(ct);
        var paths = files.SelectMany(f => new[] { f.SynologyPath, f.ThumbnailPath })
            .Where(p => !string.IsNullOrEmpty(p)).Select(p => p!).Distinct().ToList();
        var stillUsed = await db.ChatAttachments.AsNoTracking()
            .Where(a => a.Message.RoomId != roomId && (paths.Contains(a.SynologyPath) || (a.ThumbnailPath != null && paths.Contains(a.ThumbnailPath))))
            .Select(a => new { a.SynologyPath, a.ThumbnailPath }).ToListAsync(ct);
        var used = stillUsed.SelectMany(a => new[] { a.SynologyPath, a.ThumbnailPath }).Where(p => p is not null).ToHashSet();
        var orphans = files
            .SelectMany(f => new[] { new StoredChatFile(f.SynologyServer, f.SynologyPath) }
                .Concat(f.ThumbnailPath is { } t && t != f.SynologyPath ? [new StoredChatFile(f.SynologyServer, t)] : []))
            .Where(f => !used.Contains(f.Path)).Distinct().ToList();

        // Thread replies point at their parent with ON DELETE RESTRICT, so they go first;
        // everything else hangs off the room or its messages and cascades.
        while (await db.ChatMessages.Where(m => m.RoomId == roomId && m.ThreadParentId != null
                   && !db.ChatMessages.Any(c => c.ThreadParentId == m.Id)).ExecuteDeleteAsync(ct) > 0) { }
        var notePages = await IPop.Infrastructure.Notes.NoteService.RoomPagesAsync(db, roomId, log);   // these shares go with the room
        await db.ChatRooms.Where(r => r.Id == roomId).ExecuteDeleteAsync(ct);
        foreach (var member in memberIds) await IPop.Infrastructure.Notifications.ChatNotificationCleanup.StageRoomLeftAsync(db, roomId, member, ct);
        await IPop.Infrastructure.Notifications.TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        await IPop.Infrastructure.Notes.NoteService.ClearRoomNotificationsAsync(db, roomId, memberIds, log, notePages);

        return new DeleteRoomResultDto(true, null, memberIds, orphans);
    }

    public async Task<bool> BlockUserAsync(Guid userId, Guid blockedUserId, CancellationToken ct)
    {
        if (userId == blockedUserId || !await db.Users.AnyAsync(u => u.Id == blockedUserId && u.IsActive, ct)) return false;
        var existing = await db.UserBlocks.AnyAsync(b => b.UserId == userId && b.BlockedUserId == blockedUserId, ct);
        if (existing) return true;

        db.UserBlocks.Add(new UserBlock { UserId = userId, BlockedUserId = blockedUserId, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> UnblockUserAsync(Guid userId, Guid blockedUserId, CancellationToken ct)
    {
        var existing = await db.UserBlocks.FirstOrDefaultAsync(b => b.UserId == userId && b.BlockedUserId == blockedUserId, ct);
        if (existing is null) return true;

        db.UserBlocks.Remove(existing);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<Guid>> GetBlockedUserIdsAsync(Guid userId, CancellationToken ct)
    {
        return await db.UserBlocks.AsNoTracking()
            .Where(b => b.UserId == userId)
            .Select(b => b.BlockedUserId)
            .ToListAsync(ct);
    }
}
