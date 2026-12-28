using IPop.Application.Chat;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Chat;

public sealed partial class ChatService
{
    /// Mute with the state that holds afterwards. Without extendOnly this is the old overwrite. With extendOnly the room is only ever muted
    /// LONGER: not muted / expired -> muted until the new time; already muted for at least as long (or for ever) -> untouched (Applied=false).
    /// The decision is one conditional UPDATE in the database (WHERE the stored mute is shorter), never read-then-write, so two devices that
    /// snooze at the same moment cannot leave the shorter mute behind. Times are server UTC.
    public async Task<MuteResultDto> SetMuteAsync(Guid userId, Guid roomId, MuteDuration duration, bool extendOnly, CancellationToken ct)
    {
        if (!await IsMemberAsync(userId, roomId, ct)) return new MuteResultDto(false, "forbidden", false, null, false);
        if (!extendOnly)
        {
            var r = await MuteRoomAsync(userId, roomId, duration, ct);
            var row = await ReadMuteAsync(userId, roomId, ct);
            return new MuteResultDto(r.Success, r.Error, row.IsMuted, row.Until, true);
        }

        var now = DateTime.UtcNow;
        DateTime? until = duration switch
        {
            MuteDuration.OneHour => now.AddHours(1),
            MuteDuration.EightHours => now.AddHours(8),
            MuteDuration.OneWeek => now.AddDays(7),
            _ => null, // Forever
        };

        var applied = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var rows = db.ChatRoomUserSettings.Where(s => s.UserId == userId && s.RoomId == roomId);
            // Shorter than asked: not muted, or a mute that ends before `until` (an expired one ends before now < until).
            // For ever: anything that still ends. A stored mute for ever (IsMuted, no end) matches neither branch.
            rows = until is { } u
                ? rows.Where(s => !s.IsMuted || (s.MuteExpiresAt != null && s.MuteExpiresAt < u))
                : rows.Where(s => !s.IsMuted || s.MuteExpiresAt != null);
            var changed = await rows.ExecuteUpdateAsync(
                s => s.SetProperty(x => x.IsMuted, true).SetProperty(x => x.MuteExpiresAt, until), ct);
            if (changed > 0) { applied = true; break; }

            if (await db.ChatRoomUserSettings.AsNoTracking().AnyAsync(s => s.UserId == userId && s.RoomId == roomId, ct))
                break; // the row exists and its mute is already at least as long

            // No settings row yet: create it muted. A second device that creates it first wins the unique key; then try the UPDATE again.
            var fresh = new ChatRoomUserSettings { UserId = userId, RoomId = roomId, IsMuted = true, MuteExpiresAt = until };
            db.ChatRoomUserSettings.Add(fresh);
            try { await db.SaveChangesAsync(ct); applied = true; break; }
            catch (DbUpdateException) when (attempt < 2) { db.Entry(fresh).State = EntityState.Detached; }
        }

        var state = await ReadMuteAsync(userId, roomId, ct);
        return new MuteResultDto(true, null, state.IsMuted, state.Until, applied);
    }

    /// The mute that is in force now: an expired one reads as not muted.
    private async Task<(bool IsMuted, DateTime? Until)> ReadMuteAsync(Guid userId, Guid roomId, CancellationToken ct)
    {
        var s = await db.ChatRoomUserSettings.AsNoTracking()
            .Where(x => x.UserId == userId && x.RoomId == roomId)
            .Select(x => new { x.IsMuted, x.MuteExpiresAt }).FirstOrDefaultAsync(ct);
        var now = DateTime.UtcNow;
        return s is { IsMuted: true } && (s.MuteExpiresAt is null || s.MuteExpiresAt > now) ? (true, s.MuteExpiresAt) : (false, null);
    }
}
