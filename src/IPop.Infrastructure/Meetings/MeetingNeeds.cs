using IPop.Application.Notifications;
using IPop.Application.Realtime;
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
    internal const string InvitedEvent = "meeting.invited";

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

    /// The person got into the meeting or answered it themselves: besides <see cref="AnsweredAsync"/>, their invitation is read and its
    /// toasts close on every device. Reminders and "Meeting updated" have the same key and stay as they are.
    /// The Notifier (1.10 and later) closes its popup when it hears notificationsChanged and finds the row read.
    public static async Task SettledAsync(IPopDbContext db, INotificationNeeds? needs, IRealtime realtime, Guid meetingId, Guid userId, ILogger? log)
    {
        var read = 0;
        await NeedsHelper.QuietlyAsync(log, "invitation read", async () =>
        {
            var keys = Keys([meetingId], await EventsOfMeetingAsync(db, meetingId, default), []);
            var mine = db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == userId && d.Request.EventType == InvitedEvent).WithKeys(keys);
            // A second join finds nothing here and sends nothing.
            var open = await mine.Where(NotificationViews.Unread).Union(mine.Where(d => d.Needs == NotificationNeed.Rsvp && d.NeedsResolvedAt == null))
                .Select(d => new { d.RequestId, At = d.DeliveredAt ?? d.CreatedAt }).ToListAsync();
            var now = DateTime.UtcNow;
            read = await NotificationGroupActions.ApplyAsync(db, userId, "read", keys, null, null, now, default, InvitedEvent);
            foreach (var d in open.Where(d => d.At > now - NotificationCleanup.ToastLife))
                NotificationCleanup.StageClose(db, [userId], $"notif:{d.RequestId:N}", d.RequestId);
            await db.SaveChangesAsync();
        });
        await AnsweredAsync(db, needs, meetingId, userId, log);
        if (read > 0)
            await NeedsHelper.QuietlyAsync(log, "invitation read, telling the devices", async () =>
                await realtime.ToUsersAsync(await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Nik).ToListAsync(), RealtimeEvents.NotificationsChanged));
    }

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

    /// Their invitation was read or taken away with a change that is saved now: every device looks again (the Notifier closes its popup
    /// on this alone). Said here and not left to the push worker's "close" job: that worker can be off or behind. Assistants with
    /// "Act on my behalf" had a copy.
    private static Task TellAsync(IPopDbContext db, IRealtime realtime, IReadOnlyCollection<Guid> people, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "telling the devices", async () =>
        {
            if (people.Count == 0) return;
            var niks = await db.Users.AsNoTracking().Where(u => people.Contains(u.Id)
                    || db.CalendarDelegates.Any(d => d.DelegateId == u.Id && d.Level == DelegateLevel.Full && people.Contains(d.OwnerId)))
                .Select(u => u.Nik).ToListAsync();
            if (niks.Count > 0) await realtime.ToUsersAsync(niks, RealtimeEvents.NotificationsChanged);
        });

    /// After a cancellation: of the meetings in <paramref name="before"/>, the invitations of those that are cancelled now.
    public static Task CancelledAsync(IPopDbContext db, INotificationNeeds? needs, IRealtime realtime, IReadOnlyCollection<EventOf> before, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "cancelled meeting", async () =>
        {
            var ids = before.Select(e => e.MeetingId).Distinct().ToList();
            var gone = await db.Meetings.AsNoTracking().Where(m => ids.Contains(m.Id) && m.Status == MeetingStatus.Cancelled)
                .Select(m => new { m.Id, m.SourceMailId }).ToListAsync();
            if (gone.Count == 0) return;
            var meetings = gone.Select(m => m.Id).ToList();
            var people = await db.MeetingAttendees.AsNoTracking().Where(a => meetings.Contains(a.MeetingId)).Select(a => a.UserId).Distinct().ToListAsync();
            await TellAsync(db, realtime, people, log);
            await NeedsHelper.ResolveAsync(db, needs, people,
                Keys(meetings, before.Where(e => meetings.Contains(e.MeetingId)), gone.Select(m => m.SourceMailId)), NotificationNeed.Rsvp);
        });

    /// After an edit: whoever of <paramref name="before"/> is no longer on the meeting. Their event and meeting notifications are
    /// already deleted (CalendarNotifications.StageRemovedAsync); the mail that invited them stays, but asks for nothing now.
    public static Task RemovedAsync(IPopDbContext db, INotificationNeeds? needs, IRealtime realtime, Guid meetingId, IReadOnlyCollection<Guid> before, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "person taken off a meeting", async () =>
        {
            if (before.Count == 0) return;
            var here = await db.MeetingAttendees.AsNoTracking().Where(a => a.MeetingId == meetingId).Select(a => a.UserId).ToListAsync();
            var gone = before.Except(here).ToList();
            await TellAsync(db, realtime, gone, log);
            if (gone.Count > 0 && await db.Meetings.AsNoTracking().Where(m => m.Id == meetingId).Select(m => m.SourceMailId).FirstOrDefaultAsync() is { } mail)
                await NeedsHelper.ResolveAsync(db, needs, gone, Keys([], [], [mail]), NotificationNeed.Rsvp);
        });

    /// The same after an edit in Calendar, which knows the event.
    public static Task RemovedFromEventAsync(IPopDbContext db, INotificationNeeds? needs, IRealtime realtime, Guid eventId, IReadOnlyCollection<Guid> before, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "person taken off an event", async () =>
        {
            if (before.Count > 0 && await db.CalendarEvents.AsNoTracking().Where(e => e.Id == eventId).Select(e => e.MeetingId).FirstOrDefaultAsync() is { } meetingId)
                await RemovedAsync(db, needs, realtime, meetingId, before, log);
        });

    /// After an edit that may have moved these meetings: an invitation nobody answered yet waits until the new end. Only rows that
    /// wait for an answer change, so an answered one stays closed and "Meeting updated" or a reminder with the same key (RequireAsync
    /// would mark those) asks for nothing.
    public static Task MovedAsync(IPopDbContext db, IRealtime realtime, IReadOnlyCollection<Guid> meetings, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "moved meeting", async () =>
        {
            var moved = await db.Meetings.AsNoTracking().Where(m => meetings.Contains(m.Id) && m.Status != MeetingStatus.Cancelled)
                .Select(m => new { m.Id, m.SourceMailId, m.EndAt }).ToListAsync();
            var events = await db.CalendarEvents.AsNoTracking().Where(e => e.MeetingId != null && meetings.Contains(e.MeetingId.Value))
                .Select(e => new EventOf(e.MeetingId!.Value, e.Id)).ToListAsync();
            var ends = moved.SelectMany(m => Keys([m.Id], events.Where(e => e.MeetingId == m.Id), [m.SourceMailId]).Select(key => (key, m.EndAt)))
                .DistinctBy(x => x.key).ToDictionary(x => x.key, x => x.EndAt);
            var keys = ends.Keys.ToList();
            var people = await db.MeetingAttendees.AsNoTracking().Where(a => meetings.Contains(a.MeetingId)).Select(a => a.UserId).Distinct().ToListAsync();
            var waiting = await db.NotificationDeliveries.AsNoTracking()
                .Where(d => people.Contains(d.UserId) && d.TargetKey != null && keys.Contains(d.TargetKey) && d.Needs == NotificationNeed.Rsvp && d.NeedsResolvedAt == null)
                .Select(d => new { d.Id, d.TargetKey, d.NeedsUntil, d.User.Nik }).ToListAsync();
            var stale = waiting.Where(d => d.NeedsUntil != ends[d.TargetKey!]).ToList();
            foreach (var group in stale.GroupBy(d => ends[d.TargetKey!]))
            {
                var (ids, end, now) = (group.Select(d => d.Id).ToList(), group.Key, DateTime.UtcNow);
                await db.NotificationDeliveries.Where(d => ids.Contains(d.Id) && d.NeedsResolvedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.NeedsUntil, end).SetProperty(d => d.UpdatedAt, now));
            }
            if (stale.Count > 0) await realtime.ToUsersAsync(stale.Select(d => d.Nik).Distinct().ToList(), RealtimeEvents.NotificationsChanged);
        });

    /// The same after an edit in Calendar: the event, or its whole series.
    public static Task MovedEventAsync(IPopDbContext db, IRealtime realtime, Guid eventId, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "moved event", async () =>
            await MovedAsync(db, realtime, (await EventsOfSeriesAsync(db, eventId, default)).Select(e => e.MeetingId).Distinct().ToList(), log));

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
