using IPop.Application.Calls;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Application.Rbac;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.MeetingRooms;

/// Ringing people into a meeting that is running now. Nobody is rung who is Busy, in quiet hours, on a call, in a meeting
/// room, or was rung for this meeting in the last minute: they still have the notification, which is always sent.
public sealed class MeetingRings(IPopDbContext db, ILiveKitRoomAdmin liveKit, IPermissionEvaluator permissions, RoomPeopleCache people,
    MeetingRoomMedia? mediaRooms = null)
{
    public static readonly TimeSpan Again = TimeSpan.FromSeconds(60);
    private readonly MeetingRoomMedia media = mediaRooms ?? MeetingRoomMedia.Default;

    public sealed record Rung(Guid UserId, MeetingRingDto Ring);

    /// Stores the rings and says whom to ring. Empty when the meeting is not running or not in a meeting room.
    public async Task<IReadOnlyList<Rung>> StartAsync(Guid meetingId, Guid inviter, IReadOnlyCollection<Guid> invited, CancellationToken ct)
    {
        if (invited.Count == 0) return [];
        var now = DateTime.UtcNow;
        var m = await db.Meetings.AsNoTracking().Where(x => x.Id == meetingId && x.Status != MeetingStatus.Cancelled)
            .Select(x => new { x.Title, x.Location, x.StartAt, x.EndAt }).FirstOrDefaultAsync(ct);
        if (m is null || HallBooking.RoomKey(m.Location) is not { } key || Utc(m.StartAt) > now) return [];
        var rooms = await InsideRoomsAsync(now, meetingId, key, ct);
        var here = rooms.GetValueOrDefault(meetingId) ?? [];
        if (Utc(m.EndAt) <= now && here.Count == 0) return [];

        var ids = invited.Where(id => id != inviter).Distinct().ToList();
        var since = now - Again;
        var skip = rooms.Values.SelectMany(x => x).ToHashSet();
        skip.UnionWith(await db.MeetingRings.AsNoTracking().Where(r => r.MeetingId == meetingId && ids.Contains(r.UserId) && r.StartedAt > since)
            .Select(r => r.UserId).ToListAsync(ct));
        skip.UnionWith(await db.CallParticipants.AsNoTracking()
            .Where(p => ids.Contains(p.UserId) && p.Status == CallParticipantStatus.Accepted
                && (p.Call.Status == CallStatus.Active || p.Call.Status == CallStatus.Ringing))
            .Select(p => p.UserId).ToListAsync(ct));
        var candidates = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && u.IsActive)
            .Select(u => new { u.Id, u.TimeZoneId, u.PresenceManualStatus, u.PresenceBusyUntilUtc }).ToListAsync(ct);
        var quiet = await db.NotificationPreferences.AsNoTracking().Where(p => ids.Contains(p.UserId) && p.QuietHoursEnabled).ToListAsync(ct);

        var ring = new List<MeetingRing>();
        foreach (var u in candidates)
        {
            if (skip.Contains(u.Id)) continue;
            if (u.PresenceManualStatus == "busy" && (u.PresenceBusyUntilUtc is not { } until || Utc(until) > now)) continue;
            if (quiet.FirstOrDefault(p => p.UserId == u.Id) is { } q
                && NotificationGatewayService.IsInQuietHours(q, now, RoomBookingRules.ResolveZone(u.TimeZoneId))) continue;
            if (!await permissions.IsAllowedAsync(u.Id, "calls.use", null, ct)) continue;
            ring.Add(new MeetingRing { Id = Guid.NewGuid(), MeetingId = meetingId, UserId = u.Id, InvitedById = inviter, StartedAt = now,
                ExpiresAt = now + MeetingRingEvents.Lasts });
        }
        if (ring.Count == 0) return [];
        db.MeetingRings.AddRange(ring);
        await db.SaveChangesAsync(ct);
        var from = await db.Users.AsNoTracking().Where(u => u.Id == inviter).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? "";
        return ring.Select(r => new Rung(r.UserId, Dto(r, m.Title, key, from, here.Count, now))).ToList();
    }

    /// The rings of this person that are still on: a tab that opens now, or one that looks again after the meeting changed.
    public async Task<IReadOnlyList<MeetingRingDto>> LiveAsync(Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rows = await db.MeetingRings.AsNoTracking().Where(r => r.UserId == userId && r.EndedAt == null && r.ExpiresAt > now)
            .Join(db.Meetings, r => r.MeetingId, m => m.Id, (r, m) => new { Ring = r, m.Title, m.Location, m.Status,
                Invited = m.Attendees.Any(a => a.UserId == userId && a.RsvpStatus != "decline"),
                From = db.Users.Where(u => u.Id == r.InvitedById).Select(u => u.Name).FirstOrDefault() })
            .Where(x => x.Invited && x.Status != MeetingStatus.Cancelled).OrderByDescending(x => x.Ring.StartedAt).ToListAsync(ct);
        return rows.Where(x => HallBooking.RoomKey(x.Location) is not null)
            .Select(x => Dto(x.Ring, x.Title, HallBooking.RoomKey(x.Location)!, x.From ?? "", 0, now)).ToList();
    }

    /// Ends this person's open rings for a meeting. Returns them, so every device closes its card.
    public async Task<IReadOnlyList<MeetingRing>> EndAsync(Guid userId, Guid meetingId, string reason, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var open = await db.MeetingRings.Where(r => r.UserId == userId && r.MeetingId == meetingId && r.EndedAt == null && r.ExpiresAt > now).ToListAsync(ct);
        if (open.Count == 0) return [];
        foreach (var r in open) (r.EndedAt, r.EndReason) = (now, reason);
        await db.SaveChangesAsync(ct);
        return open;
    }

    /// Who is in each meeting room now, by meeting. A LiveKit that does not answer counts as nobody.
    private async Task<Dictionary<Guid, List<Guid>>> InsideRoomsAsync(DateTime now, Guid meetingId, string key, CancellationToken ct)
    {
        if (!liveKit.IsConfigured) return [];
        var locations = HallBooking.Rooms.ToDictionary(r => HallBooking.Location(r.Name), r => r.Key);
        var from = now - RoomAccess.MaxOverrun;
        var running = (await db.Meetings.AsNoTracking()
                .Where(m => m.Status != MeetingStatus.Cancelled && locations.Keys.Contains(m.Location!) && m.StartAt <= now + RoomAccess.Early && m.EndAt > from)
                .Select(m => new { m.Id, m.Location }).ToListAsync(ct))
            .Select(m => (m.Id, Key: locations[m.Location!])).Where(m => m.Id != meetingId).Append((Id: meetingId, Key: key)).ToList();
        var lists = await Task.WhenAll(running.Select(async r =>
        {
            var room = media.Room(r.Key, r.Id);
            IReadOnlyList<LiveKitParticipant>? list = null;
            try { list = await people.GetAsync(room, async () => await liveKit.ListAsync(room, CancellationToken.None), ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
            return (r.Id, People: (list ?? []).Select(p => Guid.TryParse(p.Identity, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList());
        }));
        return lists.ToDictionary(x => x.Id, x => x.People);
    }

    private static MeetingRingDto Dto(MeetingRing r, string title, string key, string from, int people, DateTime now) =>
        new(r.Id, r.MeetingId, title, key, HallBooking.NameOf(key) ?? key, r.InvitedById, from, Utc(r.StartedAt), Utc(r.ExpiresAt), people,
            Math.Max(0, (Utc(r.ExpiresAt) - now).TotalSeconds));

    private static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Utc ? t : DateTime.SpecifyKind(t, DateTimeKind.Utc);
}
