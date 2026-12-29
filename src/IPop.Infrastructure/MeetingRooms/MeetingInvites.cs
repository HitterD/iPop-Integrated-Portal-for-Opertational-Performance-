using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.MeetingRooms;

/// Inviting people from the booking or from inside the meeting really puts them on it (owner decisions 5-7, 2026-12-29).
/// The organizer always may; an invitee may while the room is not locked; a guest only while they are inside.
public sealed class MeetingInvites(IPopDbContext db, ILiveKitRoomAdmin liveKit, MeetingRoomMedia? mediaRooms = null)
{
    public const int MaxPeople = 50;
    private readonly MeetingRoomMedia media = mediaRooms ?? MeetingRoomMedia.Default;

    /// <paramref name="Error"/>: "not_found", "room_locked", "ended", "cancelled". Invited = newly on the meeting, or asked again.
    public sealed record Outcome(string? Error, IReadOnlyList<MeetingInviteResultDto> Results, IReadOnlyList<Guid> Invited);

    public async Task<Outcome> InviteAsync(Guid inviter, Guid meetingId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        try { return await TryInviteAsync(inviter, meetingId, people, ct); }
        catch (Exception e) when (IsRace(e))
        {
            // Someone invited the same people at the same moment and won: look again, once.
            db.ChangeTracker.Clear();
            return await TryInviteAsync(inviter, meetingId, people, ct);
        }
    }

    /// The other invitation wrote the same person first (23505), or the two waited for each other (40P01, 40001). EF hands these
    /// over wrapped, a deadlock even as an InvalidOperationException.
    private static bool IsRace(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
            if (x is Npgsql.PostgresException { SqlState: "23505" or "40P01" or "40001" }) return true;
        return false;
    }

    private async Task<Outcome> TryInviteAsync(Guid inviter, Guid meetingId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        var m = await db.Meetings.Include(x => x.Attendees).FirstOrDefaultAsync(x => x.Id == meetingId, ct);
        if (m is null || HallBooking.RoomKey(m.Location) is not { } key) return new("not_found", [], []);
        var organizer = m.OrganizerId == inviter;
        var role = await RoomAccess.RoleAsync(db, new Booking(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, null), inviter, ct);
        var inside = await InsideAsync(key, meetingId, ct);
        if (!organizer && role != "invited" && !(role == "guest" && inside.Contains(inviter))) return new("not_found", [], []);
        if (m.Status == MeetingStatus.Cancelled) return new("cancelled", [], []);
        var now = DateTime.UtcNow;
        // An overrunning meeting still takes people while somebody is in it.
        if (Utc(m.EndAt) <= now && inside.Count == 0) return new("ended", [], []);
        if (m.RoomLockedAt is not null && !organizer) return new("room_locked", [], []);

        var asked = people.Distinct().Take(MaxPeople).ToList();
        var known = await db.Users.AsNoTracking().Where(u => asked.Contains(u.Id) && u.IsActive).Select(u => u.Id).ToListAsync(ct);
        var removed = await db.MeetingRemovedAttendees.AsNoTracking().Where(x => x.MeetingId == meetingId && asked.Contains(x.UserId))
            .Select(x => x.UserId).ToListAsync(ct);
        var results = new List<MeetingInviteResultDto>();
        var (added, again) = (new List<Guid>(), new List<Guid>());
        foreach (var id in asked)
        {
            var att = m.Attendees.FirstOrDefault(a => a.UserId == id);
            var result = !known.Contains(id) ? MeetingInviteOutcome.NotFound
                : inside.Contains(id) ? MeetingInviteOutcome.AlreadyIn
                : id == m.OrganizerId ? MeetingInviteOutcome.AlreadyInvited
                : att is { RsvpStatus: "decline" } ? MeetingInviteOutcome.Invited
                : att is not null ? MeetingInviteOutcome.AlreadyInvited
                : removed.Contains(id) && !organizer ? MeetingInviteOutcome.Removed
                : MeetingInviteOutcome.Invited;
            results.Add(new(id, result, false));
            if (result != MeetingInviteOutcome.Invited) continue;
            if (att is not null)
            {
                (att.RsvpStatus, att.RespondedAt, att.RespondedById) = ("pending", null, null);
                again.Add(id);
            }
            else
            {
                db.MeetingAttendees.Add(new MeetingAttendee
                    { Id = Guid.NewGuid(), MeetingId = m.Id, UserId = id, Required = true, RsvpStatus = "pending", FromGroup = false });
                added.Add(id);
            }
        }
        if (added.Count + again.Count > 0)
        {
            await MeetingRemovals.StageAsync(db, m, [], added, ct);
            db.MeetingRoomGuests.RemoveRange(await db.MeetingRoomGuests.Where(g => g.MeetingId == m.Id && added.Contains(g.UserId)).ToListAsync(ct));
            if (m.ReminderMinutes is > 0 and var minutes && Utc(m.StartAt).AddMinutes(-minutes) is var sendAt && sendAt > now)
                foreach (var id in added)
                    db.MeetingReminders.Add(new MeetingReminder { Id = Guid.NewGuid(), MeetingId = m.Id, UserId = id, SendAt = sendAt });
            await db.SaveChangesAsync(ct);
        }
        return new(null, results, [.. added, .. again]);
    }

    private async Task<HashSet<Guid>> InsideAsync(string key, Guid meetingId, CancellationToken ct)
    {
        if (!liveKit.IsConfigured) return [];
        try
        {
            return (await liveKit.ListAsync(media.Room(key, meetingId), ct))
                .Select(p => Guid.TryParse(p.Identity, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return []; }
    }

    private static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Utc ? t : DateTime.SpecifyKind(t, DateTimeKind.Utc);
}
