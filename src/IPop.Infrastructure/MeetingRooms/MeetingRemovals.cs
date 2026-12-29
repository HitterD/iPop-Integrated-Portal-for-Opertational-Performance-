using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.MeetingRooms;

/// Taking someone off a hall-room meeting takes their access away until they are invited again (security audit S3). The
/// passcode stays the same, so everyone else's invitation keeps working. Other meetings have no passcode: only the person's
/// notifications go (S1).
public static class MeetingRemovals
{
    /// Refusal code of every way in (as GET /api/meetings/join) and its message.
    public const string Error = "not_invited";
    public const string Message = "You're no longer invited to this meeting. Ask the organizer to invite you again.";

    public static Task<bool> IsRemovedAsync(IPopDbContext db, Guid meetingId, Guid userId, CancellationToken ct) =>
        db.MeetingRemovedAttendees.AsNoTracking().AnyAsync(x => x.MeetingId == meetingId && x.UserId == userId, ct);

    /// Stages it with the edit of the attendee list; the caller saves (TargetNotifications.SaveSkippingDeletedAsync), so the
    /// lost place, the block, the guest pass and the notifications commit together. Call after the passcode was synced.
    public static async Task StageAsync(IPopDbContext db, Meeting m, IReadOnlyCollection<Guid> removed, IReadOnlyCollection<Guid> added, CancellationToken ct)
    {
        if (added.Count > 0)
        {
            db.MeetingRemovedAttendees.RemoveRange(await db.MeetingRemovedAttendees.Where(x => x.MeetingId == m.Id && added.Contains(x.UserId)).ToListAsync(ct));
            // Invited directly now: the place they had through the chat group must not come back over it.
            db.MeetingWithdrawnAttendees.RemoveRange(await db.MeetingWithdrawnAttendees.Where(x => x.MeetingId == m.Id && added.Contains(x.UserId)).ToListAsync(ct));
        }
        if (removed.Count == 0) return;
        await Meetings.CalendarNotifications.StageRemovedAsync(db, m.Id, removed, ct);
        if (m.RoomPassword is null) return;
        foreach (var userId in removed)
            db.MeetingRemovedAttendees.Add(new MeetingRemovedAttendee { MeetingId = m.Id, UserId = userId, RemovedAt = DateTime.UtcNow });
        db.MeetingRoomGuests.RemoveRange(await db.MeetingRoomGuests.Where(x => x.MeetingId == m.Id && removed.Contains(x.UserId)).ToListAsync(ct));
    }

    /// Open notification lists of those among <paramref name="people"/> who were taken off a meeting just now. A hint: never fails.
    public static async Task RefreshInboxesAsync(IPopDbContext db, IRealtime realtime, IEnumerable<Guid> people, CancellationToken ct)
    {
        try
        {
            var (ids, since) = (people.Distinct().ToList(), DateTime.UtcNow.AddMinutes(-1));
            var niks = await db.Users.AsNoTracking()
                .Where(u => ids.Contains(u.Id) && db.MeetingRemovedAttendees.Any(x => x.UserId == u.Id && x.RemovedAt > since))
                .Select(u => u.Nik).ToListAsync(ct);
            if (niks.Count > 0) await realtime.ToUsersAsync(niks, RealtimeEvents.NotificationsChanged, ct: ct);
        }
        catch { /* the list is right on the next load */ }
    }
}
