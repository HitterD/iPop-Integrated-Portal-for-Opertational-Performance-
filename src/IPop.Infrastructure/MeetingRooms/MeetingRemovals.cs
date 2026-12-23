using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.MeetingRooms;

/// Taking someone off a hall-room meeting takes their access away until they are invited again (security audit S3). The
/// passcode stays the same, so everyone else's invitation keeps working. Other meetings have no passcode: nothing to do.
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
            db.MeetingRemovedAttendees.RemoveRange(await db.MeetingRemovedAttendees.Where(x => x.MeetingId == m.Id && added.Contains(x.UserId)).ToListAsync(ct));
        if (removed.Count == 0 || m.RoomPassword is null) return;
        foreach (var userId in removed)
            db.MeetingRemovedAttendees.Add(new MeetingRemovedAttendee { MeetingId = m.Id, UserId = userId, RemovedAt = DateTime.UtcNow });
        db.MeetingRoomGuests.RemoveRange(await db.MeetingRoomGuests.Where(x => x.MeetingId == m.Id && removed.Contains(x.UserId)).ToListAsync(ct));
        await StageClearNotificationsAsync(db, m.Id, removed, ct);
    }

    /// Their copies of everything about this meeting. Three links point to it: Calls, the calendar event, and for a room
    /// reminder only the room ("?tab=rooms&amp;join="), so reminders are found by the reminder they came from.
    private static async Task StageClearNotificationsAsync(IPopDbContext db, Guid meetingId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        var calls = $"/calls?tab=scheduled&meeting={meetingId}";
        var links = (await db.CalendarEvents.AsNoTracking().Where(e => e.MeetingId == meetingId).Select(e => e.Id).ToListAsync(ct))
            .Select(id => $"/calendar?event={id}").Append(calls);
        var reminders = (await db.MeetingReminders.AsNoTracking().Where(r => r.MeetingId == meetingId && people.Contains(r.UserId)).Select(r => r.Id).ToListAsync(ct))
            .Select(id => $"meetings-reminder-{id:N}").ToList();
        var mine = db.NotificationDeliveries.Where(d => people.Contains(d.UserId) && d.Request.EventType.StartsWith("meeting."));
        var rows = await mine.Where(d => reminders.Contains(d.Request.IdempotencyKey)).ToListAsync(ct);
        foreach (var link in links)
        {
            var more = link + "&";
            rows.AddRange(await mine.Where(d => d.Request.TargetUrl == link || d.Request.TargetUrl!.StartsWith(more)).ToListAsync(ct));
        }
        db.NotificationDeliveries.RemoveRange(rows.Distinct());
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
