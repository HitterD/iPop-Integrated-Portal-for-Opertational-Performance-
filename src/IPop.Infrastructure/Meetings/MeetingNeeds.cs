using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Meetings;

/// "Needs action" of an invitation (rsvp): it ends when the person answers, the meeting is cancelled or they are taken off it.
/// One invitation can have three keys: event:{id} when sent from Calendar, meeting:{id} from Calls, mail:{id} when it was a mail.
/// Call these after the change is committed; a failure is logged and never fails what the person did.
public static class MeetingNeeds
{
    /// A meeting's calendar row. Cancelling deletes the row, so it is read before.
    public sealed record EventOf(Guid MeetingId, Guid EventId);

    /// The person answered (or an assistant did for them).
    public static Task AnsweredAsync(IPopDbContext db, INotificationNeeds? needs, Guid meetingId, Guid userId, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "answer to a meeting invitation", async () =>
        {
            var events = await EventsOfMeetingAsync(db, meetingId, default);
            var mail = await db.Meetings.AsNoTracking().Where(m => m.Id == meetingId).Select(m => m.SourceMailId).FirstOrDefaultAsync();
            await NeedsHelper.ResolveAsync(db, needs, [userId], Keys([meetingId], events, [mail]), NotificationNeed.Rsvp);
        });

    /// Before cancelling one meeting.
    public static Task<List<EventOf>> EventsOfMeetingAsync(IPopDbContext db, Guid meetingId, CancellationToken ct) =>
        db.CalendarEvents.AsNoTracking().Where(e => e.MeetingId == meetingId).Select(e => new EventOf(meetingId, e.Id)).ToListAsync(ct);

    /// Before deleting a calendar event: its meeting, and every other date of its series (the scope may cover them).
    public static async Task<List<EventOf>> EventsOfSeriesAsync(IPopDbContext db, Guid eventId, CancellationToken ct)
    {
        var e = await db.CalendarEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { x.MeetingId, x.SeriesId }).FirstOrDefaultAsync(ct);
        if (e is null) return [];
        return await db.CalendarEvents.AsNoTracking()
            .Where(x => x.MeetingId != null && (x.MeetingId == e.MeetingId || (e.SeriesId != null && x.SeriesId == e.SeriesId)))
            .Select(x => new EventOf(x.MeetingId!.Value, x.Id)).ToListAsync(ct);
    }

    /// After a cancellation: of the meetings in <paramref name="before"/>, the invitations of those that are cancelled now.
    public static Task CancelledAsync(IPopDbContext db, INotificationNeeds? needs, IReadOnlyCollection<EventOf> before, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "cancelled meeting", async () =>
        {
            var ids = before.Select(e => e.MeetingId).Distinct().ToList();
            var gone = await db.Meetings.AsNoTracking().Where(m => ids.Contains(m.Id) && m.Status == MeetingStatus.Cancelled)
                .Select(m => new { m.Id, m.SourceMailId }).ToListAsync();
            if (gone.Count == 0) return;
            var meetings = gone.Select(m => m.Id).ToList();
            var people = await db.MeetingAttendees.AsNoTracking().Where(a => meetings.Contains(a.MeetingId)).Select(a => a.UserId).Distinct().ToListAsync();
            await NeedsHelper.ResolveAsync(db, needs, people,
                Keys(meetings, before.Where(e => meetings.Contains(e.MeetingId)), gone.Select(m => m.SourceMailId)), NotificationNeed.Rsvp);
        });

    /// After an edit: whoever of <paramref name="before"/> is no longer on the meeting. Their event and meeting notifications are
    /// already deleted (CalendarNotifications.StageRemovedAsync); the mail that invited them stays, but asks for nothing now.
    public static Task RemovedAsync(IPopDbContext db, INotificationNeeds? needs, Guid meetingId, IReadOnlyCollection<Guid> before, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "person taken off a meeting", async () =>
        {
            if (before.Count == 0 || await db.Meetings.AsNoTracking().Where(m => m.Id == meetingId).Select(m => m.SourceMailId).FirstOrDefaultAsync() is not { } mail) return;
            var here = await db.MeetingAttendees.AsNoTracking().Where(a => a.MeetingId == meetingId).Select(a => a.UserId).ToListAsync();
            await NeedsHelper.ResolveAsync(db, needs, before.Except(here).ToList(), Keys([], [], [mail]), NotificationNeed.Rsvp);
        });

    /// The same after an edit in Calendar, which knows the event.
    public static Task RemovedFromEventAsync(IPopDbContext db, INotificationNeeds? needs, Guid eventId, IReadOnlyCollection<Guid> before, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "person taken off an event", async () =>
        {
            if (before.Count > 0 && await db.CalendarEvents.AsNoTracking().Where(e => e.Id == eventId).Select(e => e.MeetingId).FirstOrDefaultAsync() is { } meetingId)
                await RemovedAsync(db, needs, meetingId, before, log);
        });

    /// The composer saves the meeting after its mail was sent, so the mail's notification learns here that it is an invitation
    /// (Mail checks the same when it publishes later). Only for the organizer's own mail.
    public static Task InvitedByMailAsync(IPopDbContext db, INotificationNeeds? needs, Guid meetingId, IReadOnlyCollection<Guid> invited, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "mail invitation", async () =>
        {
            if (needs is null || invited.Count == 0) return;
            var m = await db.Meetings.AsNoTracking().Where(x => x.Id == meetingId && x.SourceMailId != null
                    && db.Mails.Any(mail => mail.Id == x.SourceMailId && mail.SenderId == x.OrganizerId))
                .Select(x => new { Mail = x.SourceMailId!.Value, x.EndAt }).FirstOrDefaultAsync();
            if (m is null) return;
            var waiting = await db.MeetingAttendees.AsNoTracking().Where(a => a.MeetingId == meetingId && a.RsvpStatus == "pending" && invited.Contains(a.UserId))
                .Select(a => a.UserId).ToListAsync();
            if (waiting.Count > 0)
                await needs.RequireAsync(waiting, NotificationTargetKey.For("mail", m.Mail), NotificationNeed.Rsvp, m.EndAt, CancellationToken.None);
        });

    private static List<string> Keys(IEnumerable<Guid> meetings, IEnumerable<EventOf> events, IEnumerable<Guid?> mails) =>
    [
        .. meetings.Select(id => NotificationTargetKey.For("meeting", id)),
        .. events.Select(e => NotificationTargetKey.For("event", e.EventId)),
        .. mails.OfType<Guid>().Select(id => NotificationTargetKey.For("mail", id)),
    ];
}
