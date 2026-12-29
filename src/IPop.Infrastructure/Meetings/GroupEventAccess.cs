using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Meetings;

/// Owner rule 2026-12-29: whoever leaves a chat group, or is removed from it, loses the group's coming events (a running one is
/// coming too) and keeps the past ones; back in the group, the coming ones are back. Their attendee row goes, so every reader
/// (feed, detail, search, ICS, reminders, room access) follows without a rule of its own. Only rows with
/// <see cref="MeetingAttendee.FromGroup"/> true: the organizer, direct invitations and rows from before the column stay.
/// Stage* only stages; the caller saves it with its own change (TargetNotifications.SaveSkippingDeletedAsync).
public static class GroupEventAccess
{
    /// Stage with the membership's LeftAt.
    public static async Task StageLeftAsync(IPopDbContext db, Guid roomId, Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await StageWithdrawAsync(db, await db.MeetingAttendees.Include(a => a.Meeting)
            .Where(a => a.UserId == userId && a.FromGroup == true && a.Meeting.RoomId == roomId && a.Meeting.EndAt > now).ToListAsync(ct), now, ct);
    }

    /// Stage with the new membership: the coming events they lost, with the answer they gave.
    public static async Task StageBackAsync(IPopDbContext db, Guid roomId, Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var lost = await db.MeetingWithdrawnAttendees.Where(x => x.UserId == userId)
            .Join(db.Meetings.Where(m => m.RoomId == roomId && m.EndAt > now), x => x.MeetingId, m => m.Id, (x, m) => new { Row = x, Meeting = m }).ToListAsync(ct);
        if (lost.Count == 0) return;
        var ids = lost.Select(x => x.Meeting.Id).ToList();
        var allDay = await AllDayAsync(db, ids, ct);
        var present = await db.MeetingAttendees.Where(a => a.UserId == userId && ids.Contains(a.MeetingId)).Select(a => a.MeetingId).ToListAsync(ct);
        foreach (var (row, m) in lost.Where(x => IsAhead(x.Meeting, allDay, now)).Select(x => (x.Row, x.Meeting)))
        {
            db.MeetingWithdrawnAttendees.Remove(row);
            if (present.Contains(m.Id)) continue;
            var same = row.StartAt == m.StartAt && row.EndAt == m.EndAt;
            db.MeetingAttendees.Add(new MeetingAttendee
            {
                Id = Guid.NewGuid(), MeetingId = m.Id, UserId = userId, FromGroup = true, Required = row.Required,
                RsvpStatus = same ? row.RsvpStatus : "pending", Note = row.Note,
                RespondedAt = same ? row.RespondedAt : null, RespondedById = same ? row.RespondedById : null,
            });
            if (m.ReminderMinutes is > 0 and var minutes && m.StartAt.AddMinutes(-minutes) is var sendAt && sendAt > now)
                db.MeetingReminders.Add(new MeetingReminder { Id = Guid.NewGuid(), MeetingId = m.Id, UserId = userId, SendAt = sendAt });
        }
        db.MeetingRemovedAttendees.RemoveRange(await db.MeetingRemovedAttendees.Where(x => x.UserId == userId && ids.Contains(x.MeetingId)).ToListAsync(ct));
    }

    /// Stage with a new time of <paramref name="m"/> (attendees loaded): a past event moved ahead is a coming one, so whoever left
    /// the group since then does not get it. Returns them: the form being saved still lists them, which is not a new invitation.
    public static async Task<IReadOnlyList<Guid>> StageMovedAsync(IPopDbContext db, Meeting m, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (m.RoomId is not { } roomId || m.EndAt <= now) return [];
        var auto = m.Attendees.Where(a => a.FromGroup == true).ToList();
        if (auto.Count == 0) return [];
        var people = auto.Select(a => a.UserId).ToList();
        var here = await db.ChatRoomMembers.Where(x => x.RoomId == roomId && x.LeftAt == null && people.Contains(x.UserId)).Select(x => x.UserId).ToListAsync(ct);
        var gone = await StageWithdrawAsync(db, auto.Where(a => !here.Contains(a.UserId)).ToList(), now, ct);
        foreach (var a in gone) m.Attendees.Remove(a);
        return gone.Select(a => a.UserId).ToList();
    }

    // ---------------------------------------------------------------- written at the same moment

    /// After a group event (or its series) was saved: someone may have left while it was being made, and their leave could not see
    /// it yet. Each side looks again after its own commit, so one of the two always sees the other. Returns who is out.
    public static async Task<IReadOnlyList<Guid>> RecheckCreatedAsync(IPopDbContext db, Guid? meetingId, CancellationToken ct)
    {
        if (meetingId is not { } id) return [];
        var now = DateTime.UtcNow;
        var series = await db.CalendarEvents.AsNoTracking().Where(e => e.MeetingId == id).Select(e => e.SeriesId).FirstOrDefaultAsync(ct);
        return await SaveQuietlyAsync(db, async () => (await StageWithdrawAsync(db, await db.MeetingAttendees.Include(a => a.Meeting)
            .Where(a => a.FromGroup == true && a.Meeting.RoomId != null && a.Meeting.EndAt > now
                && (a.MeetingId == id || (series != null && db.CalendarEvents.Any(e => e.MeetingId == a.MeetingId && e.SeriesId == series)))
                && !db.ChatRoomMembers.Any(m => m.RoomId == a.Meeting.RoomId && m.UserId == a.UserId && m.LeftAt == null))
            .ToListAsync(ct), now, ct)).Select(a => a.UserId).Distinct().ToList(), ct);
    }

    /// The other side of <see cref="RecheckCreatedAsync"/>: after a leave or removal was saved.
    public static Task RecheckLeftAsync(IPopDbContext db, Guid roomId, Guid userId, CancellationToken ct) =>
        SaveQuietlyAsync(db, async () => { await StageLeftAsync(db, roomId, userId, ct); return []; }, ct);

    private static async Task<IReadOnlyList<Guid>> SaveQuietlyAsync(IPopDbContext db, Func<Task<IReadOnlyList<Guid>>> stage, CancellationToken ct)
    {
        try
        {
            var people = await stage();
            if (db.ChangeTracker.HasChanges()) await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
            return people;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();   // the other side withdrew the same rows first
            return [];
        }
    }

    // ---------------------------------------------------------------- helpers

    /// Takes the coming ones of <paramref name="rows"/> away (meetings loaded): place, unsent reminder, notifications and, for a
    /// meeting room, the guest pass and the passcode (MeetingRemovals: refused, and put out when inside).
    private static async Task<List<MeetingAttendee>> StageWithdrawAsync(IPopDbContext db, List<MeetingAttendee> rows, DateTime now, CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var allDay = await AllDayAsync(db, rows.Select(a => a.MeetingId).Distinct().ToList(), ct);
        var gone = rows.Where(a => a.UserId != a.Meeting.OrganizerId && IsAhead(a.Meeting, allDay, now)).ToList();
        foreach (var person in gone.GroupBy(a => a.UserId))
        {
            var (userId, ids) = (person.Key, person.Select(a => a.MeetingId).ToList());
            await CalendarNotifications.StageRemovedAsync(db, ids, userId, ct);
            db.MeetingReminders.RemoveRange(await db.MeetingReminders.Where(r => r.UserId == userId && r.SentAt == null && ids.Contains(r.MeetingId)).ToListAsync(ct));
            db.MeetingRoomGuests.RemoveRange(await db.MeetingRoomGuests.Where(g => g.UserId == userId && ids.Contains(g.MeetingId)).ToListAsync(ct));
            var blocked = await db.MeetingRemovedAttendees.Where(x => x.UserId == userId && ids.Contains(x.MeetingId)).Select(x => x.MeetingId).ToListAsync(ct);
            foreach (var a in person)
            {
                db.MeetingWithdrawnAttendees.Add(new MeetingWithdrawnAttendee
                {
                    MeetingId = a.MeetingId, UserId = userId, Required = a.Required, RsvpStatus = a.RsvpStatus, Note = a.Note,
                    RespondedAt = a.RespondedAt, RespondedById = a.RespondedById, StartAt = a.Meeting.StartAt, EndAt = a.Meeting.EndAt, WithdrawnAt = now,
                });
                if (a.Meeting.RoomPassword is not null && !blocked.Contains(a.MeetingId))
                    db.MeetingRemovedAttendees.Add(new MeetingRemovedAttendee { MeetingId = a.MeetingId, UserId = userId, RemovedAt = now });
            }
        }
        db.MeetingAttendees.RemoveRange(gone);
        return gone;
    }

    private static async Task<HashSet<Guid>> AllDayAsync(IPopDbContext db, List<Guid> meetings, CancellationToken ct) =>
        [.. await db.CalendarEvents.Where(e => e.AllDay && e.MeetingId != null && meetings.Contains(e.MeetingId.Value)).Select(e => e.MeetingId!.Value).ToListAsync(ct)];

    /// Not over yet. All-day bounds are dates kept as UTC midnights: they end with the office day, not at 07:00 the next morning.
    private static bool IsAhead(Meeting m, HashSet<Guid> allDay, DateTime now) =>
        m.EndAt > (allDay.Contains(m.Id) ? RoomBookingRules.Local(now, RoomBookingRules.ResolveZone(null)) : now);
}
