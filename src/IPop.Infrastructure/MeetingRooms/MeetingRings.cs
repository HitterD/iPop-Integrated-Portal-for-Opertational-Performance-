using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.MeetingRooms;

/// Ringing people into a meeting that is running now. Nobody is rung who is Busy, in quiet hours, on a call, in a meeting
/// room, or was rung for this meeting in the last minute: they still have the notification, which is always sent.
public sealed class MeetingRings(IPopDbContext db, ILiveKitRoomAdmin liveKit, IPermissionEvaluator permissions, RoomPeopleCache people,
    MeetingRoomMedia? mediaRooms = null) : IMeetingRings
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
        // One at a time per meeting until the rings are saved: two people inviting the same colleague together ring them once.
        await using var turn = db.Database.IsNpgsql() && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        if (turn is not null)
        {
            var lockKey = $"ipop-meeting-ring-{meetingId:N}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))", ct);
        }
        // Busy, quiet hours, meeting notifications off, on a call: the same answer the push gives.
        var skip = await PushDispatcher.NotRungAsync(db, ids, now, ct);
        skip.UnionWith(rooms.Values.SelectMany(x => x));
        skip.UnionWith(await db.MeetingRings.AsNoTracking().Where(r => r.MeetingId == meetingId && ids.Contains(r.UserId) && r.StartedAt > since)
            .Select(r => r.UserId).ToListAsync(ct));
        var active = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && u.IsActive).Select(u => u.Id).ToListAsync(ct);

        var ring = new List<MeetingRingRow>();
        foreach (var id in active)
        {
            if (skip.Contains(id) || !await permissions.IsAllowedAsync(id, "calls.use", null, ct)) continue;
            ring.Add(new MeetingRingRow { Id = Guid.NewGuid(), MeetingId = meetingId, UserId = id, InvitedById = inviter, StartedAt = now,
                ExpiresAt = now + MeetingRingEvents.Lasts });
        }
        if (ring.Count == 0) return [];
        db.MeetingRings.AddRange(ring);
        foreach (var r in ring) PushDispatcher.StageMeetingRing(db, r.Id);   // one save: a ring is never without its push
        await db.SaveChangesAsync(ct);
        if (turn is not null) await turn.CommitAsync(ct);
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
    public async Task<IReadOnlyList<MeetingRingRow>> EndAsync(Guid userId, Guid meetingId, string reason, CancellationToken ct)
    {
        var ended = await StageEndedAsync(db, [meetingId], [userId], reason, ct);
        if (ended.Count > 0) await db.SaveChangesAsync(ct);
        return ended;
    }

    /// Cancelled, taken off, joined or declined: the open rings end with the change that caused it (the caller saves).
    /// People null = everyone.
    public static async Task<IReadOnlyList<MeetingRingRow>> StageEndedAsync(IPopDbContext db, IReadOnlyCollection<Guid> meetings,
        IReadOnlyCollection<Guid>? people, string reason, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var open = await db.MeetingRings.Where(r => meetings.Contains(r.MeetingId) && r.EndedAt == null && r.ExpiresAt > now
            && (people == null || people.Contains(r.UserId))).ToListAsync(ct);
        foreach (var r in open)
        {
            (r.EndedAt, r.EndReason) = (now, reason);
            PushDispatcher.StageMeetingRing(db, r.Id);
        }
        return open;
    }

    // ── What the push worker reads (IMeetingRings) ───────────────────────────

    public async Task<MeetingRing?> GetAsync(Guid ringId, CancellationToken ct) =>
        (await ReadAsync(db.MeetingRings.AsNoTracking().Where(r => r.Id == ringId), ct)).FirstOrDefault();

    public async Task<IReadOnlyList<MeetingRing>> NewestAsync(Guid meetingId, IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
        (await ReadAsync(db.MeetingRings.AsNoTracking().Where(r => r.MeetingId == meetingId && userIds.Contains(r.UserId)), ct))
            .GroupBy(r => r.UserId).Select(g => g.OrderByDescending(r => r.StartedAt).First()).ToList();

    private async Task<List<MeetingRing>> ReadAsync(IQueryable<MeetingRingRow> rows, CancellationToken ct) =>
        (await rows.Join(db.Meetings, r => r.MeetingId, m => m.Id, (r, m) => new { Ring = r, m.Title, m.Location,
                From = db.Users.Where(u => u.Id == r.InvitedById).Select(u => u.Name).FirstOrDefault() }).ToListAsync(ct))
            .ConvertAll(x => new MeetingRing(x.Ring.Id, x.Ring.MeetingId, x.Ring.UserId, x.Title,
                HallBooking.NameOf(HallBooking.KnownRoomKey(x.Location)) ?? "", x.From ?? "", Utc(x.Ring.StartedAt), Utc(x.Ring.ExpiresAt),
                x.Ring.EndedAt is { } at ? Utc(at) : null, x.Ring.EndReason));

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

    private static MeetingRingDto Dto(MeetingRingRow r, string title, string key, string from, int people, DateTime now) =>
        new(r.Id, r.MeetingId, title, key, HallBooking.NameOf(key) ?? key, r.InvitedById, from, Utc(r.StartedAt), Utc(r.ExpiresAt), people,
            Math.Max(0, (Utc(r.ExpiresAt) - now).TotalSeconds));

    private static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Utc ? t : DateTime.SpecifyKind(t, DateTimeKind.Utc);
}
