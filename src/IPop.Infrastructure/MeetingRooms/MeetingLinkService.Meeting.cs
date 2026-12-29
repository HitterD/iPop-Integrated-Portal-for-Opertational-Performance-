using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Hall;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.MeetingRooms;

/// A meeting opened by its id, for the people it was made for: being invited is the key, so no Meeting ID and no passcode.
public sealed partial class MeetingLinkService
{
    private static readonly TimeSpan MineAhead = TimeSpan.FromHours(1);

    public async Task<MeetingOpenResult> OpenMeetingAsync(Guid userId, Guid meetingId, CancellationToken ct)
    {
        var row = await db.Meetings.AsNoTracking().Where(m => m.Id == meetingId)
            .Select(m => new Row(m.Id, m.MeetingCode ?? "", m.Title, m.StartAt, m.EndAt, m.Location, m.Status, m.OrganizerId, m.RoomPassword,
                m.RoomPasswordPrevious, m.RoomLockedAt, m.RoomLockedById))
            .FirstOrDefaultAsync(ct);
        if (row is null || HallBooking.RoomKey(row.Location) is null) return new(null, "not_found");
        var role = await RoomAccess.RoleAsync(db, new Booking(row.Id, row.Title, row.StartAt, row.EndAt, row.OrganizerId, null), userId, ct);
        if (role == "removed") return new(null, MeetingRemovals.Error);
        if (!RoomAccess.MayEnter(role)) return new(null, "password_required");
        return new(await DescribeAsync(row, userId, ct), null);
    }

    public async Task<(MeetingOpenResult Check, MeetingRoomJoinResult? Join)> JoinMeetingAsync(Guid userId, Guid meetingId, CancellationToken ct)
    {
        var check = await OpenMeetingAsync(userId, meetingId, ct);
        if (check.Link is not { State: MeetingLinkState.Ready } link) return (check, null);
        // The room service looks at the role, the lock and which booking holds the room once more.
        var join = await rooms.JoinAsync(userId, link.RoomKey, null, meetingId, ct);
        if (join.Error is "no_booking" or "room_locked")
        {
            var again = await OpenMeetingAsync(userId, meetingId, ct);
            if (again.Link is not { State: MeetingLinkState.Ready }) return (again, null);
        }
        return (check, join);
    }

    public async Task<Guid?> MineInRoomAsync(Guid userId, string roomKey, CancellationToken ct)
    {
        if (HallBooking.NameOf(roomKey) is not { } name) return null;
        var (loc, now) = (HallBooking.Location(name), DateTime.UtcNow);
        var until = now + MineAhead;
        return await db.Meetings.AsNoTracking()
            .Where(m => m.Location == loc && m.Status != MeetingStatus.Cancelled && m.EndAt > now && m.StartAt <= until
                && (m.OrganizerId == userId || m.Attendees.Any(a => a.UserId == userId)))
            .OrderBy(m => m.StartAt).Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
    }
}
