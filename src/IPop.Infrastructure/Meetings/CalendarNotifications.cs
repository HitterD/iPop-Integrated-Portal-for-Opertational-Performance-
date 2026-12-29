using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Meetings;

/// Notifications follow the calendar (audit 2026-12-23, S1/S2): someone who loses access loses their copies, a deleted event
/// or cancelled meeting leaves "Message deleted". Stage* only stages; the caller saves it with its own change
/// (TargetNotifications.SaveSkippingDeletedAsync).
public static class CalendarNotifications
{
    public const string ClientSlug = "meetings";
    private const string CancelledType = "meeting.cancelled";
    private const string ForwardPrefix = "forward-";

    /// Key of the copy of an invitation that goes to the invitee's "Act on my behalf" assistants. Its link is only "/calendar",
    /// so the key says which meeting and whose invitation it was. The tail lets a person be invited again.
    public static string ForwardKey(Guid meetingId, Guid ownerId) => $"{ForwardPrefix}{meetingId:N}-{ownerId:N}-{Tail()}";

    /// Key of a notification about an iDesk Zoom booking (its link is only the date); null when the id is too long for one.
    public static string? ZoomKey(string bookingId) => bookingId.Length <= 80 ? $"{ZoomSource(bookingId)}-{Tail()}" : null;

    private static string ZoomSource(string bookingId) => $"zoom-{bookingId}";
    private static string Tail() => Guid.NewGuid().ToString("N")[..8];

    // ---------------------------------------------------------------- access taken away

    /// People taken off a meeting: their copies of everything about it, and those of the assistants who got the invitation for
    /// them. Three links point to a meeting: Calls, the calendar event, and before 2026-12-29 a room reminder named only
    /// the room ("?tab=rooms&amp;join="), so reminders are found by the reminder they came from.
    public static async Task StageRemovedAsync(IPopDbContext db, Guid meetingId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        if (people.Count == 0) return;
        await MeetingRooms.MeetingRings.StageEndedAsync(db, [meetingId], people, IPop.Application.MeetingRooms.MeetingRingEvents.Removed, ct);
        var rows = await CopiesAsync(db, people, await LinksAsync(db, meetingId, ct), await ReminderKeysAsync(db, meetingId, people, ct), ct);
        foreach (var owner in people)
            rows.AddRange(await KeyedAsync(db, $"{ForwardPrefix}{meetingId:N}-{owner:N}", ct));
        StageRemove(db, rows);
    }

    /// The same for one person and many meetings at once (they left a chat group with a long series): their notifications are read once.
    public static async Task StageRemovedAsync(IPopDbContext db, IReadOnlyCollection<Guid> meetings, Guid person, CancellationToken ct)
    {
        if (meetings.Count == 0) return;
        await MeetingRooms.MeetingRings.StageEndedAsync(db, meetings, [person], IPop.Application.MeetingRooms.MeetingRingEvents.Removed, ct);
        var links = (await db.CalendarEvents.AsNoTracking().Where(e => e.MeetingId != null && meetings.Contains(e.MeetingId.Value)).Select(e => e.Id).ToListAsync(ct))
            .Select(id => $"/calendar?event={id}").Concat(meetings.Select(id => $"/calls?tab=scheduled&meeting={id}")).ToHashSet();
        var keys = (await db.MeetingReminders.AsNoTracking().Where(r => r.UserId == person && meetings.Contains(r.MeetingId)).Select(r => r.Id).ToListAsync(ct))
            .Select(id => $"{ClientSlug}-reminder-{id:N}").ToHashSet();
        var mine = await db.NotificationDeliveries.Include(d => d.Request)
            .Where(d => d.UserId == person && d.Request.Client.ClientId == ClientSlug && d.Request.EventType != CancelledType).ToListAsync(ct);
        // A link with more query ("&date=") names the same event: every id has the same length.
        var rows = mine.Where(d => keys.Contains(d.Request.IdempotencyKey)
            || (d.Request.TargetUrl is { } url && (links.Contains(url) || links.Any(l => url.StartsWith(l + "&", StringComparison.Ordinal))))).ToList();
        var (prefix, owner) = ($"{ClientSlug}-{ForwardPrefix}", $"-{person:N}-");
        var forwards = meetings.Select(id => $"{prefix}{id:N}{owner}").ToList();
        rows.AddRange((await db.NotificationDeliveries.Include(d => d.Request)
            .Where(d => d.Request.Client.ClientId == ClientSlug && d.Request.IdempotencyKey.StartsWith(prefix) && d.Request.IdempotencyKey.Contains(owner)).ToListAsync(ct))
            .Where(d => forwards.Any(f => d.Request.IdempotencyKey.StartsWith(f, StringComparison.Ordinal))));
        StageRemove(db, rows);
    }

    /// <paramref name="delegateId"/> may no longer act for <paramref name="ownerId"/>: the invitations forwarded to them go.
    /// <paramref name="sharingEnded"/>: nothing is shared with them any more, so the notices that it was go too.
    public static async Task StageDelegateLostAsync(IPopDbContext db, Guid ownerId, Guid delegateId, bool sharingEnded, CancellationToken ct)
    {
        var (prefix, owner) = ($"{ClientSlug}-{ForwardPrefix}", $"-{ownerId:N}-");
        StageRemove(db, await db.NotificationDeliveries
            .Where(d => d.UserId == delegateId && d.Request.Client.ClientId == ClientSlug
                && d.Request.IdempotencyKey.StartsWith(prefix) && d.Request.IdempotencyKey.Contains(owner)).ToListAsync(ct));
        if (sharingEnded) await TargetNotifications.StageRemoveForUserAsync(db, delegateId, "calendar.delegate", $"/calendar/person/{ownerId}", ct);
    }

    /// People dropped from an iDesk Zoom booking (<paramref name="rows"/>: their calendar entries): invitation, moves and reminder.
    public static async Task StageZoomRemovedAsync(IPopDbContext db, string bookingId, IReadOnlyCollection<CalendarEvent> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        var copies = (await KeyedAsync(db, ZoomSource(bookingId), ct)).Where(d => rows.Any(r => r.OwnerId == d.UserId)).ToList();
        foreach (var r in rows) copies.AddRange(await CopiesAsync(db, [r.OwnerId], [$"/calendar?event={r.Id}"], [], ct));
        StageRemove(db, copies);
    }

    // ---------------------------------------------------------------- the event is gone

    /// A meeting was cancelled or deleted. Call before its calendar rows are gone. The cancellation notice itself stays readable.
    /// Its invitations, also those forwarded to assistants, are read: the Notifier closes a popup only when its row is not unread.
    public static async Task StageMeetingDeletedAsync(IPopDbContext db, Guid meetingId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        var copies = await CopiesAsync(db, people, await LinksAsync(db, meetingId, ct), await ReminderKeysAsync(db, meetingId, people, ct), ct);
        await StageDeletedAsync(db, copies, ct);   // loads the requests too
        await NotificationCleanup.StageMessageDeletedAsync(db, ClientSlug, $"{ForwardPrefix}{meetingId:N}", ct);
        var now = DateTime.UtcNow;
        foreach (var d in copies.Where(d => d.Request.EventType == MeetingNeeds.InvitedEvent).Concat(await KeyedAsync(db, $"{ForwardPrefix}{meetingId:N}", ct))
            .Where(d => d.Status is not (NotificationStatus.Read or NotificationStatus.Acknowledged)))
            (d.Status, d.ReadAt, d.UpdatedAt) = (NotificationStatus.Read, d.ReadAt ?? now, now);
        await MeetingRooms.MeetingRings.StageEndedAsync(db, [meetingId], null, IPop.Application.MeetingRooms.MeetingRingEvents.Cancelled, ct);
    }

    /// A personal event was deleted: its owner's reminder.
    public static async Task StageEventDeletedAsync(IPopDbContext db, Guid eventId, Guid ownerId, CancellationToken ct) =>
        await StageDeletedAsync(db, await CopiesAsync(db, [ownerId], [$"/calendar?event={eventId}"], [], ct), ct);

    public static async Task StageZoomCancelledAsync(IPopDbContext db, string bookingId, IReadOnlyCollection<CalendarEvent> rows, CancellationToken ct)
    {
        await NotificationCleanup.StageMessageDeletedAsync(db, ClientSlug, ZoomSource(bookingId), ct);
        foreach (var r in rows) await StageEventDeletedAsync(db, r.Id, r.OwnerId, ct);
    }

    // ---------------------------------------------------------------- written at the same moment

    /// After a publish: the meeting was cancelled or someone was taken off it while the notification was being made.
    /// Best-effort, the change itself is already saved.
    public static async Task RecheckAsync(IPopDbContext db, Guid meetingId, IReadOnlyCollection<Guid> people, ILogger? log)
    {
        if (people.Count == 0) return;
        try
        {
            var m = await db.Meetings.AsNoTracking().Where(x => x.Id == meetingId).Select(x => new { x.Status, x.OrganizerId }).FirstOrDefaultAsync();
            if (m is null) return;
            if (m.Status == MeetingStatus.Cancelled) await StageMeetingDeletedAsync(db, meetingId, people, default);
            else
            {
                var here = await db.MeetingAttendees.AsNoTracking().Where(a => a.MeetingId == meetingId && people.Contains(a.UserId)).Select(a => a.UserId).ToListAsync();
                var gone = people.Except(here).Where(p => p != m.OrganizerId).ToList();
                if (gone.Count == 0) return;
                await StageRemovedAsync(db, meetingId, gone, default);
            }
            await TargetNotifications.SaveSkippingDeletedAsync(db, default);
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Notification recheck of meeting {Meeting} failed", meetingId);
            TargetNotifications.ForgetUnsaved(db);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<List<string>> LinksAsync(IPopDbContext db, Guid meetingId, CancellationToken ct) =>
        (await db.CalendarEvents.AsNoTracking().Where(e => e.MeetingId == meetingId).Select(e => e.Id).ToListAsync(ct))
            .Select(id => $"/calendar?event={id}").Append($"/calls?tab=scheduled&meeting={meetingId}").ToList();

    private static async Task<List<string>> ReminderKeysAsync(IPopDbContext db, Guid meetingId, IReadOnlyCollection<Guid> people, CancellationToken ct) =>
        (await db.MeetingReminders.AsNoTracking().Where(r => r.MeetingId == meetingId && people.Contains(r.UserId)).Select(r => r.Id).ToListAsync(ct))
            .Select(id => $"{ClientSlug}-reminder-{id:N}").ToList();

    /// These people's copies with one of the links (exactly, or with more query) or keys. Read through the people: their rows
    /// are indexed, the links are not.
    private static async Task<List<NotificationDelivery>> CopiesAsync(IPopDbContext db, IReadOnlyCollection<Guid> people, List<string> links, List<string> keys, CancellationToken ct)
    {
        var mine = db.NotificationDeliveries.Where(d => people.Contains(d.UserId) && d.Request.Client.ClientId == ClientSlug && d.Request.EventType != CancelledType);
        var rows = keys.Count == 0 ? [] : await mine.Where(d => keys.Contains(d.Request.IdempotencyKey)).ToListAsync(ct);
        foreach (var link in links)
        {
            var more = link + "&";
            rows.AddRange(await mine.Where(d => d.Request.TargetUrl == link || d.Request.TargetUrl!.StartsWith(more)).ToListAsync(ct));
        }
        return rows;
    }

    private static Task<List<NotificationDelivery>> KeyedAsync(IPopDbContext db, string source, CancellationToken ct)
    {
        var prefix = $"{ClientSlug}-{source}-";
        return db.NotificationDeliveries.Where(d => d.Request.Client.ClientId == ClientSlug && d.Request.IdempotencyKey.StartsWith(prefix)).ToListAsync(ct);
    }

    private static void StageRemove(IPopDbContext db, IEnumerable<NotificationDelivery> copies)
    {
        var rows = copies.Distinct().ToList();
        db.NotificationDeliveries.RemoveRange(rows);
        foreach (var d in rows.Where(Recent)) NotificationCleanup.StageClose(db, [d.UserId], $"notif:{d.RequestId:N}", d.RequestId);
    }

    private static async Task StageDeletedAsync(IPopDbContext db, List<NotificationDelivery> copies, CancellationToken ct)
    {
        var ids = copies.Select(d => d.RequestId).Distinct().ToList();
        if (ids.Count == 0) return;
        NotificationCleanup.StageDeletedText(await db.NotificationRequests.Where(r => ids.Contains(r.Id)).ToListAsync(ct));
        foreach (var g in copies.Where(Recent).GroupBy(d => d.RequestId))
            NotificationCleanup.StageClose(db, g.Select(d => d.UserId).Distinct().ToList(), $"notif:{g.Key:N}", g.Key);
    }

    private static bool Recent(NotificationDelivery d) => (d.DeliveredAt ?? d.CreatedAt) > DateTime.UtcNow - NotificationCleanup.ToastLife;
}
