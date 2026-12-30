using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Meeting notifications and live-refresh helpers (split from MeetingEndpoints to keep each file small).
public static partial class MeetingEndpoints
{
    /// The meeting.invited text. A meeting in an SJA Hall room adds its passcode ("Passcode: 123 456"), so a guest
    /// the invitee forwards it to can get in; the recipients are the invitees themselves (v2 §1.4). Never in the link.
    public static string InviteMessage(string who, string title, DateTime startUtc, string? location, string? roomPassword) =>
        $"{who} invited you to \"{title}\" on {startUtc.ToLocalTime():dd MMM, HH:mm}." + RoomPasswordLine(location, roomPassword);

    /// " Passcode: 123 456" for a hall-room meeting with a passcode, else "".
    public static string RoomPasswordLine(string? location, string? roomPassword) =>
        IPop.Application.Hall.HallBooking.RoomKey(location) is not null && !string.IsNullOrEmpty(roomPassword)
            ? $" Passcode: {IPop.Application.Hall.RoomPasswords.Format(roomPassword)}"
            : "";

    /// Notifications after a create. A mail invitation (SourceMailId) already told its recipients through mail.new, so only a
    /// hall-room meeting still sends meeting.invited: the mail does not carry the room password.
    public static async Task PublishCreatedAsync(IPopDbContext db, INotificationGatewayService notifs, MeetingDto dto, IReadOnlyList<Guid> invited,
        Guid? sourceMailId, ILogger? log, CancellationToken ct)
    {
        if (sourceMailId is null)
        {
            await PublishInvitedAsync(notifs, dto, invited, ct, log);
            await CalendarDelegateEndpoints.ForwardInvitesAsync(db, notifs, log, dto.Id, invited, dto.Title, dto.StartAt, dto.OrganizerName, null, ct);
        }
        else if (IPop.Application.Hall.HallBooking.RoomKey(dto.Location) is not null && !string.IsNullOrEmpty(dto.RoomPassword))
        {
            await PublishInvitedAsync(notifs, dto, invited, ct, log);
        }
    }

    /// <see cref="SyncRoomPassword"/> plus a Meeting ID that no other meeting has (the unique index would turn the rare clash
    /// of two random 9-digit IDs into a failed save).
    public static async Task SyncRoomPasswordAsync(IPopDbContext db, Meeting m, CancellationToken ct)
    {
        SyncRoomPassword(m);
        for (var i = 0; i < 5 && m.MeetingCode is { } code
            && await db.Meetings.AsNoTracking().AnyAsync(x => x.MeetingCode == code && x.Id != m.Id, ct); i++)
            m.MeetingCode = IPop.Application.Hall.MeetingCodes.New();
    }

    public record RoomPasswordDto(string Password);

    /// Change passcode (Meeting rooms 10): the invitees' iPop invitation is updated with the new passcode (people already
    /// inside stay connected; the old link stops working). Delegates are not told: the passcode is for the invitees.
    public static async Task PublishPasscodeChangedAsync(IPopDbContext db, INotificationGatewayService? notifs, ILogger? log, Guid meetingId,
        CancellationToken ct)
    {
        if (notifs is null) return;
        var m = await db.Meetings.AsNoTracking().Where(x => x.Id == meetingId)
            .Select(x => new { x.Title, x.OrganizerId, x.RoomPassword, Organizer = x.Organizer.Name }).FirstOrDefaultAsync(ct);
        if (m?.RoomPassword is null) return;
        var invited = await db.MeetingAttendees.AsNoTracking()
            .Where(a => a.MeetingId == meetingId && a.UserId != m.OrganizerId && a.RsvpStatus != "decline").Select(a => a.UserId).ToListAsync(ct);
        await PublishBestEffortAsync(notifs, log, "meeting.updated", $"New passcode: {m.Title}",
            $"{m.Organizer} changed the passcode of \"{m.Title}\". The old link no longer works. Passcode: {IPop.Application.Hall.RoomPasswords.Format(m.RoomPassword)}",
            invited, "normal", $"/calls?tab=scheduled&meeting={meetingId}", m.OrganizerId);
        await IPop.Infrastructure.Meetings.CalendarNotifications.RecheckAsync(db, meetingId, invited, log);
    }

    /// meeting.invited to every invitee (not the organizer), deep-linked to the meeting.
    /// Best-effort (see <see cref="PublishBestEffortAsync"/>): the meeting is already saved.
    public static Task PublishInvitedAsync(INotificationGatewayService notifs, MeetingDto dto, IReadOnlyList<Guid> invited, CancellationToken ct, ILogger? log = null)
    {
        return PublishBestEffortAsync(notifs, log, "meeting.invited", $"Meeting invite: {dto.Title}",
            InviteMessage(dto.OrganizerName, dto.Title, dto.StartAt, dto.Location, dto.RoomPassword),
            invited, "normal", $"/calls?tab=scheduled&meeting={dto.Id}", dto.OrganizerId);
    }

    /// A meetings notification after a write that has already been saved. It runs on the
    /// request's scoped DbContext, so it must be awaited — a `_ =` fire-and-forget publish
    /// races the next query on the same context ("A second operation was started on this
    /// context") and turns a successful save into a 500. CancellationToken.None so a client
    /// disconnect can't abort it halfway; any failure is logged and never fails the request.
    public static async Task PublishBestEffortAsync(INotificationGatewayService? notifs, ILogger? log,
        string eventType, string title, string message, IReadOnlyCollection<Guid> userIds, string priority, string? targetUrl,
        Guid? actorId = null, string? idempotencyKey = null)
    {
        if (notifs is null || userIds.Count == 0) return;
        try
        {
            await notifs.PublishInternalAsync("meetings", eventType, title, message,
                new NotificationTarget(UserIds: userIds.ToList()), actorId, idempotencyKey, priority, targetUrl, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Publishing {EventType} notification to {Count} user(s) failed; the change itself was saved.", eventType, userIds.Count);
        }
    }

    internal static ILogger? NotifyLog(HttpContext http) =>
        http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("IPop.Api.Endpoints.MeetingNotifications");

    /// Needs action of invitations (<see cref="IPop.Infrastructure.Meetings.MeetingNeeds"/>); null in tests without it.
    internal static INotificationNeeds? NeedsOf(HttpContext http) => http.RequestServices.GetService<INotificationNeeds>();

    /// After any answer: the ring ends and nothing waits for it any more. The invitation is read too, unless an assistant
    /// answered (the person has not seen it then).
    private static async Task CloseInvitationAsync(HttpContext http, IPopDbContext db, IRealtime realtime, Guid meetingId, Guid attendee, string? response,
        bool byDelegate)
    {
        var declined = string.Equals(response?.Trim(), "decline", StringComparison.OrdinalIgnoreCase);
        await IPop.Api.MeetingRooms.MeetingRingSignal.RepliedAsync(http, attendee, meetingId, declined, CancellationToken.None);   // the answer is saved: a closed tab changes nothing
        if (byDelegate) { await IPop.Infrastructure.Meetings.MeetingNeeds.AnsweredAsync(db, NeedsOf(http), meetingId, attendee, NotifyLog(http)); return; }
        await IPop.Infrastructure.Meetings.MeetingNeeds.SettledAsync(db, NeedsOf(http), realtime, meetingId, attendee, NotifyLog(http));
        http.RequestServices.GetService<IPop.Infrastructure.Notifications.Push.PushQueue>()?.Notify();
    }

    public enum CancelResult { Applied, AlreadyCancelled, NotFound, Forbidden }

    /// Live refresh for a meeting: meetingChanged(meetingId) + calendarChanged to the organizer,
    /// every current attendee and alsoNotify (e.g. attendees an edit just removed). Meetings
    /// write calendar rows, so both views resync. Best-effort: a hub failure never fails the request.
    public static async Task NotifyMeetingChangedAsync(IPopDbContext db, IRealtime realtime, Guid meetingId,
        IEnumerable<Guid> alsoNotify, CancellationToken ct)
    {
        try
        {
            var ids = await db.MeetingAttendees.AsNoTracking().Where(a => a.MeetingId == meetingId).Select(a => a.UserId).ToListAsync(ct);
            ids.AddRange(await db.Meetings.AsNoTracking().Where(m => m.Id == meetingId).Select(m => m.OrganizerId).ToListAsync(ct));
            ids.AddRange(alsoNotify);
            var niks = await NiksAsync(db, ids, ct);
            if (niks.Count == 0) return;
            await realtime.ToUsersAsync(niks, RealtimeEvents.MeetingChanged, meetingId, ct);
            await realtime.ToUsersAsync(niks, RealtimeEvents.CalendarChanged, ct: ct);
        }
        catch { /* realtime is a hint; clients re-fetch on next load */ }
    }

    /// calendarChanged to the given users (personal calendar events have no attendees).
    public static async Task NotifyCalendarChangedAsync(IPopDbContext db, IRealtime realtime, IEnumerable<Guid> userIds, CancellationToken ct)
    {
        try
        {
            var niks = await NiksAsync(db, userIds, ct);
            if (niks.Count > 0) await realtime.ToUsersAsync(niks, RealtimeEvents.CalendarChanged, ct: ct);
        }
        catch { /* realtime is a hint */ }
    }

    /// Many meetings of a repeating series changed or went at once: calendarChanged, and meetingChanged that names none of them
    /// (lists, a ring and the banner of a missed one ask again).
    public static async Task NotifySeriesChangedAsync(IPopDbContext db, IRealtime realtime, IEnumerable<Guid> userIds, CancellationToken ct)
    {
        try
        {
            var niks = await NiksAsync(db, userIds, ct);
            if (niks.Count == 0) return;
            await realtime.ToUsersAsync(niks, RealtimeEvents.MeetingChanged, Guid.Empty, ct);
            await realtime.ToUsersAsync(niks, RealtimeEvents.CalendarChanged, ct: ct);
        }
        catch { /* realtime is a hint */ }
    }

    /// Someone is out of a chat group or back in it: their coming group events went or came (GroupEventAccess), with the
    /// notifications. No meeting is named: lists reload, an open detail of another meeting stays.
    public static async Task NotifyGroupEventsAsync(IPopDbContext db, IRealtime realtime, Guid userId, CancellationToken ct)
    {
        try
        {
            var niks = await NiksAsync(db, [userId], ct);
            await realtime.ToUsersAsync(niks, RealtimeEvents.MeetingChanged, Guid.Empty, ct);
            await realtime.ToUsersAsync(niks, RealtimeEvents.CalendarChanged, ct: ct);
            await realtime.ToUsersAsync(niks, RealtimeEvents.NotificationsChanged, ct: ct);
        }
        catch { /* realtime is a hint */ }
    }

    private static async Task<List<string>> NiksAsync(IPopDbContext db, IEnumerable<Guid> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToList();
        if (ids.Count == 0) return [];
        return await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => u.Nik).ToListAsync(ct);
    }
}
