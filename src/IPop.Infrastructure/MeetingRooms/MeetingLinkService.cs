using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.MeetingRooms;

/// Meeting links (Meeting rooms 10): a booking is found by its 9-digit Meeting ID and opened with its 6-digit passcode.
/// The server decides everything: the passcode, the 10-minute window (RoomAccess), the lock and the room capacity.
public sealed partial class MeetingLinkService(IPopDbContext db, IMeetingRoomService rooms, ILiveKitRoomAdmin liveKit, RoomPasswordLimiter limiter,
    RoomOccupancyTracker occupancy, MeetingRoomMedia? mediaRooms = null, ILogger<MeetingLinkService>? log = null) : IMeetingLinkService
{
    private readonly MeetingRoomMedia media = mediaRooms ?? MeetingRoomMedia.Default;

    private sealed record Row(Guid Id, string Code, string Title, DateTime StartAt, DateTime EndAt, string? Location, string Status,
        Guid OrganizerId, string? Password, string? Previous, DateTime? LockedAt, Guid? LockedById);

    public async Task<MeetingLinkResult> OpenAsync(Guid userId, string? code, string? passcode, CancellationToken ct)
    {
        var (fail, row) = await CheckAsync(userId, code, passcode, ct);
        return fail ?? new MeetingLinkResult(await DescribeAsync(row!, userId, ct), null, RoomPasswordLimiter.MaxAttempts);
    }

    public async Task<(MeetingLinkResult Check, MeetingRoomJoinResult? Join)> JoinAsync(Guid userId, string? code, string? passcode,
        CancellationToken ct)
    {
        var (fail, row) = await CheckAsync(userId, code, passcode, ct);
        if (fail is not null) return (fail, null);
        var link = await DescribeAsync(row!, userId, ct);
        var check = new MeetingLinkResult(link, null, RoomPasswordLimiter.MaxAttempts);
        if (link.State != MeetingLinkState.Ready) return (check, null);
        var join = await rooms.JoinAsync(userId, link.RoomKey, null, link.MeetingId, ct);
        // The window closed or the lock went on between the two looks: report the state, not a bare error.
        if (join.Error is "no_booking" or "room_locked")
        {
            var again = await DescribeAsync(row!, userId, ct);
            if (again.State != MeetingLinkState.Ready) return (check with { Link = again }, null);
        }
        return (check, join);
    }

    /// One reserved attempt per look (refunded when right), so a Meeting ID that does not exist, a wrong passcode and a
    /// passcode of the wrong meeting all cost the same and answer the same.
    private async Task<(MeetingLinkResult? Fail, Row? Row)> CheckAsync(Guid userId, string? code, string? passcode, CancellationToken ct)
    {
        if (!limiter.TryConsume(userId, RoomPasswordLimiter.AnyMeeting)) return (Refused(userId), null);
        var c = MeetingCodes.Normalize(code);
        var row = c is null ? null : await db.Meetings.AsNoTracking().Where(m => m.MeetingCode == c)
            .Select(m => new Row(m.Id, m.MeetingCode!, m.Title, m.StartAt, m.EndAt, m.Location, m.Status, m.OrganizerId, m.RoomPassword,
                m.RoomPasswordPrevious, m.RoomLockedAt, m.RoomLockedById))
            .FirstOrDefaultAsync(ct);
        if (row is not null && HallBooking.RoomKey(row.Location) is not null)
        {
            if (RoomPasswords.Matches(row.Password, passcode))
            {
                limiter.Refund(userId, RoomPasswordLimiter.AnyMeeting);
                if (await MeetingRemovals.IsRemovedAsync(db, row.Id, userId, ct)) return (new MeetingLinkResult(null, MeetingRemovals.Error), null);
                return (null, row);
            }
            // The attempt stays spent: an old passcode is still a wrong one, it only gets a clearer page.
            // Only the state and who to ask: an old passcode shows no booking details.
            if (RoomPasswords.Matches(row.Previous, passcode))
            {
                var organizer = await db.Users.AsNoTracking().Where(u => u.Id == row.OrganizerId).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? "";
                var old = new MeetingLinkDto(Guid.Empty, row.Code, "", "", "", default, default, row.OrganizerId, organizer,
                    MeetingLinkState.OldPasscode, default, [], 0, 0, false);
                return (new MeetingLinkResult(old, null, limiter.Status(userId, RoomPasswordLimiter.AnyMeeting).Left), null);
            }
        }
        return (Refused(userId), null);
    }

    private MeetingLinkResult Refused(Guid userId)
    {
        var (left, wait) = limiter.Status(userId, RoomPasswordLimiter.AnyMeeting);
        return left > 0
            ? new MeetingLinkResult(null, "wrong", left)
            : new MeetingLinkResult(null, "too_many_attempts", 0, Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)));
    }

    private async Task<MeetingLinkDto> DescribeAsync(Row m, Guid userId, CancellationToken ct)
    {
        var key = HallBooking.RoomKey(m.Location)!;
        var room = await db.HallRooms.AsNoTracking().Where(r => r.Key == key).Select(r => new { r.Name, r.Capacity }).FirstOrDefaultAsync(ct);
        var organizer = await db.Users.AsNoTracking().Where(u => u.Id == m.OrganizerId).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? "";
        var invited = await db.MeetingAttendees.AsNoTracking().CountAsync(a => a.MeetingId == m.Id && a.RsvpStatus != "decline", ct);
        var (start, end) = (Utc(m.StartAt), Utc(m.EndAt));
        var now = DateTime.UtcNow;
        string state;
        IReadOnlyList<MeetingRoomPerson> people = [];
        // Past its end a booking only holds the room while people stay (overrun): ask LiveKit first, so an emptied room
        // reads "ended" here and not only at Join.
        if (m.Status != MeetingStatus.Cancelled && now >= end && now < end + RoomAccess.MaxOverrun && liveKit.IsConfigured)
            try { await BookingMediaSession.ObserveAsync(db, liveKit, occupancy, media, key, now, ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { /* unknown: the tracker decides */ }
        if (m.Status == MeetingStatus.Cancelled) state = MeetingLinkState.Cancelled;
        else if ((await RoomAccess.BookingsAsync(db, key, now, occupancy.Snapshot(key, now), ct)).Current?.MeetingId == m.Id)
        {
            state = MeetingLinkState.Ready;
            people = await PeopleAsync(key, m.Id, ct);
            var inside = people.Any(p => p.UserId == userId);
            if (m.LockedAt is not null && m.OrganizerId != userId && !inside
                && !await db.MeetingAttendees.AsNoTracking().AnyAsync(a => a.MeetingId == m.Id && a.UserId == userId, ct)) state = MeetingLinkState.Locked;
        }
        else state = now < start - RoomAccess.Early ? MeetingLinkState.Early : MeetingLinkState.Ended;
        var locked = (state is MeetingLinkState.Ready or MeetingLinkState.Locked) && m.LockedAt is not null;
        var lockedBy = locked && m.LockedById is { } by
            ? await db.Users.AsNoTracking().Where(u => u.Id == by).Select(u => u.Name).FirstOrDefaultAsync(ct) : null;
        return new MeetingLinkDto(m.Id, m.Code, key, room?.Name ?? key, m.Title, start, end, m.OrganizerId, organizer, state,
            start - RoomAccess.Early, people, invited, room?.Capacity ?? HallLimits.RoomCapacity, m.OrganizerId == userId,
            locked ? Utc(m.LockedAt!.Value) : null, lockedBy);
    }

    /// Who is in the booking's media room now (LiveKit; names from the Users table). Empty when LiveKit is not reachable:
    /// the prep screen then just shows no faces, joining still decides for real.
    private async Task<IReadOnlyList<MeetingRoomPerson>> PeopleAsync(string key, Guid meetingId, CancellationToken ct)
    {
        if (!liveKit.IsConfigured) return [];
        try
        {
            var ids = (await liveKit.ListAsync(media.Room(key, meetingId), ct))
                .Where(p => !p.Identity.StartsWith("EG_", StringComparison.Ordinal))
                .Select(p => Guid.TryParse(p.Identity, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Distinct().ToList();
            if (ids.Count == 0) return [];
            var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);
            return ids.Select(id => new MeetingRoomPerson(id, names.GetValueOrDefault(id) ?? "", false, false)).ToList();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            log?.LogDebug(e, "Meeting room {Room}: people listing failed", key);
            return [];
        }
    }

    public async Task<MeetingInvitationDto?> InvitationAsync(Guid userId, Guid meetingId, CancellationToken ct)
    {
        var m = await db.Meetings.AsNoTracking()
            .Where(x => x.Id == meetingId && x.Status != MeetingStatus.Cancelled
                && (x.OrganizerId == userId || x.Attendees.Any(a => a.UserId == userId && a.RsvpStatus != "decline")))
            .Select(x => new { x.MeetingCode, x.RoomPassword, x.Title, x.Location, x.StartAt, x.EndAt, x.OrganizerId, x.TimeZone,
                Organizer = x.Organizer.Name, OrganizerZone = x.Organizer.TimeZoneId })
            .FirstOrDefaultAsync(ct);
        if (m is not { MeetingCode: { } code, RoomPassword: { } passcode } || HallBooking.RoomKey(m.Location) is not { } key) return null;
        var name = await db.HallRooms.AsNoTracking().Where(r => r.Key == key).Select(r => r.Name).FirstOrDefaultAsync(ct) ?? key;
        var start = Utc(m.StartAt);
        // The zone of the browser that booked it, else the organizer's saved zone, else the office's (WIB).
        var zone = RoomBookingRules.ResolveZone(string.IsNullOrWhiteSpace(m.TimeZone) ? m.OrganizerZone : m.TimeZone);
        return new MeetingInvitationDto(meetingId, code, passcode, m.Title, key, name, start, Utc(m.EndAt), m.OrganizerId, m.Organizer,
            (int)zone.GetUtcOffset(start).TotalMinutes);
    }

    public async Task<string?> SetLockAsync(Guid userId, Guid meetingId, bool locked, CancellationToken ct)
    {
        var m = await db.Meetings.FirstOrDefaultAsync(x => x.Id == meetingId, ct);
        if (m is null) return "not_found";
        if (m.OrganizerId != userId) return "forbidden";
        if (m.Status == MeetingStatus.Cancelled) return "cancelled";
        if (HallBooking.RoomKey(m.Location) is not { } key) return "not_hall_room";
        if (locked)
        {
            var now = DateTime.UtcNow;
            if ((await RoomAccess.BookingsAsync(db, key, now, occupancy.Snapshot(key, now), ct)).Current?.MeetingId != meetingId)
                return "not_running";
            m.RoomLockedAt ??= now;
            m.RoomLockedById = userId;
        }
        else (m.RoomLockedAt, m.RoomLockedById) = (null, null);
        await db.SaveChangesAsync(ct);
        // People inside see "Locked" from the room metadata; best effort (the booking worker rewrites it within 30 s).
        try { await RoomMetadata.PublishAsync(db, liveKit, occupancy, key, DateTime.UtcNow, ct, mediaRooms: media); }
        catch (Exception e) when (!ct.IsCancellationRequested) { log?.LogWarning(e, "Meeting room {Room}: metadata update failed", key); }
        return null;
    }

    public async Task<int> ForgetGuestsOutsideAsync(Guid meetingId, CancellationToken ct)
    {
        var location = await db.Meetings.AsNoTracking().Where(m => m.Id == meetingId).Select(m => m.Location).FirstOrDefaultAsync(ct);
        if (HallBooking.RoomKey(location) is not { } key) return 0;
        if (!await db.MeetingRoomGuests.AnyAsync(g => g.MeetingId == meetingId, ct)) return 0;
        if (!liveKit.IsConfigured) return 0;
        List<Guid> inside;
        try
        {
            inside = (await liveKit.ListAsync(media.Room(key, meetingId), ct))
                .Select(p => Guid.TryParse(p.Identity, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            log?.LogWarning(e, "Meeting {Meeting}: guests kept after a passcode change (LiveKit not reachable)", meetingId);
            return 0;
        }
        return await db.MeetingRoomGuests.Where(g => g.MeetingId == meetingId && !inside.Contains(g.UserId)).ExecuteDeleteAsync(ct);
    }

    private static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Utc ? t : DateTime.SpecifyKind(t, DateTimeKind.Utc);
}
