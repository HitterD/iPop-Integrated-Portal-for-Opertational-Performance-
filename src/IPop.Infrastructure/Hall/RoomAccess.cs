using IPop.Application.Hall;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hall;

/// A hall-room booking as RoomAccess sees it. <see cref="Password"/> is for server-side checks only — never put it in a
/// DTO for someone who is not the organizer or a non-declined attendee.
public record Booking(Guid MeetingId, string Title, DateTime StartAt, DateTime EndAt, Guid OrganizerId, string? Password);

/// Who may use a room now. Role: "organizer" | "invited" | "guest" (entered the password before) | "outsider" | "free"
/// (no booking holds the room: nobody may join, "Use now" may book it).
public record RoomAccessInfo(Booking? Current, Booking? Next, string Role);

/// What the caller knows about people in the room: <see cref="Occupied"/> now (LiveKit, without EG_ recorders) and
/// <see cref="LastEmptyAtUtc"/>, the last moment the room was seen empty (RoomOccupancyTracker; app start when unknown).
public readonly record struct RoomOccupancy(bool Occupied, DateTime LastEmptyAtUtc)
{
    /// Nobody inside.
    public static RoomOccupancy Empty => new(false, DateTime.MaxValue);
    /// Occupied and never seen empty (tests, and "occupied since forever").
    public static RoomOccupancy Continuous => new(true, DateTime.MinValue);
}

/// The one place that decides room access (meeting rooms v2 §1). A booking's lock window is
/// [StartAt − 10 min, max(EndAt, last moment the room still had people)). Admin has no bypass.
public static class RoomAccess
{
    public static readonly TimeSpan Early = TimeSpan.FromMinutes(10);
    /// A booking never holds the room longer than this after its EndAt, however long people stay.
    public static readonly TimeSpan MaxOverrun = TimeSpan.FromHours(4);
    private static readonly TimeZoneInfo Office = OfficeZone();

    /// Current = the latest active booking whose window has started and which ends after today's local midnight
    /// (Asia/Jakarta — never yesterday's), if it has not ended — or it overruns: the room is occupied now, has not been
    /// seen empty since its EndAt (a reconnect into an emptied room does not revive it), EndAt was less than
    /// <see cref="MaxOverrun"/> ago, and no booking starting at or after its EndAt has opened its window since (a cancelled
    /// one included). Next = the earliest booking whose window has not started yet.
    public static async Task<RoomAccessInfo> ForAsync(IPopDbContext db, string roomKey, Guid userId, DateTime nowUtc, RoomOccupancy occupancy,
        CancellationToken ct)
    {
        var (current, next) = await BookingsAsync(db, roomKey, nowUtc, occupancy, ct);
        if (current is null) return new(null, next, "free");
        return new(current, next, await RoleAsync(db, current, userId, ct));
    }

    /// The room's Current and Next booking (same rules as <see cref="ForAsync"/>) without a viewer — for the booking
    /// worker and the room metadata, which then ask <see cref="RoleAsync"/> per person.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> ClaimGates = new();

    public static async Task<(Booking? Current, Booking? Next)> BookingsAsync(IPopDbContext db, string roomKey, DateTime nowUtc,
        RoomOccupancy occupancy, CancellationToken ct)
    {
        var gate = ClaimGates.GetOrAdd(roomKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
        try
        {
            // Cross-process serialization on PostgreSQL; transaction-scoped advisory lock is independent of mutable Meetings.
            if (db.Database.IsNpgsql() && db.Database.CurrentTransaction is null)
            {
                transaction = await db.Database.BeginTransactionAsync(ct);
                var lockKey = "ipop-meeting-room-" + roomKey;
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))", ct);
            }
            var result = await BookingsCoreAsync(db, roomKey, nowUtc, occupancy, ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return result;
        }
        finally
        {
            if (transaction is not null) await transaction.DisposeAsync();
            gate.Release();
        }
    }

    private static async Task<(Booking? Current, Booking? Next)> BookingsCoreAsync(IPopDbContext db, string roomKey, DateTime nowUtc,
        RoomOccupancy occupancy, CancellationToken ct)
    {
        var name = HallBooking.Rooms.FirstOrDefault(r => r.Key == roomKey).Name;
        if (name is null) return (null, null);
        var loc = HallBooking.Location(name);
        var windowOpen = nowUtc + Early;   // StartAt − 10 min ≤ now  ⇔  StartAt ≤ now + 10 min
        var dayStart = DayStartUtc(nowUtc);
        var bookings = db.Meetings.AsNoTracking().Where(m => m.Status != MeetingStatus.Cancelled && m.Location == loc);

        var latest = await bookings.Where(m => m.StartAt <= windowOpen && m.EndAt > dayStart).OrderByDescending(m => m.StartAt)
            .Select(m => new Booking(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, m.RoomPassword)).FirstOrDefaultAsync(ct);
        var current = latest is not null && nowUtc < latest.EndAt ? latest : null;
        // An overrun belongs only to the last booking that took the room: once a booking that starts at or after its end
        // has opened its window — even if that one was cancelled since — the overrun is over (people are moved out).
        // Cancelled bookings that started before this one's end (a slot freed and rebooked) do not count.
        if (current is null && latest is not null && Overruns(latest, nowUtc, occupancy))
        {
            if (!await TakenSinceAsync(db, loc, latest, windowOpen, ct)) current = latest;
        }
        // Immutable claims survive cancellation, relocation and rescheduling. An earlier booking that already
        // lost this physical room can never claim it again, even while its scheduled EndAt is still in the future.
        var owner = await db.MeetingRoomOwnerships.AsNoTracking().Where(x => x.RoomKey == roomKey)
            .OrderByDescending(x => x.WindowStartAt).ThenByDescending(x => x.ClaimedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        if (current is not null && owner?.MeetingId != current.MeetingId)
        {
            var candidateId = current.MeetingId;
            var claimed = await db.MeetingRoomOwnerships.AnyAsync(x => x.RoomKey == roomKey && x.MeetingId == candidateId, ct);
            var created = await db.Meetings.Where(x => x.Id == candidateId).Select(x => x.CreatedAt).SingleAsync(ct);
            if (claimed || (owner is not null && WindowStart(current) <= owner.WindowStartAt && created <= owner.ClaimedAt))
                current = null;
            else
            {
                var claim = new MeetingRoomOwnership { RoomKey = roomKey, MeetingId = candidateId,
                    WindowStartAt = owner is not null && WindowStart(current) <= owner.WindowStartAt
                        ? owner.WindowStartAt.AddTicks(10) : WindowStart(current), ClaimedAt = nowUtc };
                db.MeetingRoomOwnerships.Add(claim);
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException)
                {
                    db.Entry(claim).State = EntityState.Detached; // concurrent claim of this same booking
                }
                var latestOwner = await db.MeetingRoomOwnerships.AsNoTracking().Where(x => x.RoomKey == roomKey)
                    .OrderByDescending(x => x.WindowStartAt).ThenByDescending(x => x.ClaimedAt).ThenByDescending(x => x.Id)
                    .Select(x => x.MeetingId).FirstOrDefaultAsync(ct);
                if (latestOwner != candidateId) current = null;
            }
        }
        var next = await bookings.Where(m => m.StartAt > windowOpen).OrderBy(m => m.StartAt)
            .Select(m => new Booking(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, m.RoomPassword)).FirstOrDefaultAsync(ct);
        return (current, next);
    }

    private static Task<bool> TakenSinceAsync(IPopDbContext db, string loc, Booking b, DateTime windowOpen, CancellationToken ct) =>
        db.Meetings.AsNoTracking().AnyAsync(m => m.Location == loc && m.Id != b.MeetingId && m.StartAt >= b.EndAt && m.StartAt <= windowOpen, ct);

    /// <see cref="BookingsAsync"/> of every open room for the room LIST only, in three queries and without the rooms' locks: a
    /// lock is taken only for a room whose current booking still has to claim it (or lost it). Never use it to let someone in.
    /// The bookings carry no password.
    public static async Task<Dictionary<string, (Booking? Current, Booking? Next)>> ListBookingsAsync(IPopDbContext db, DateTime nowUtc,
        Func<string, RoomOccupancy> occupancy, CancellationToken ct)
    {
        var rooms = HallBooking.Rooms.Select(r => (r.Key, Location: HallBooking.Location(r.Name))).ToList();
        var locations = rooms.Select(r => r.Location).ToList();
        var windowOpen = nowUtc + Early;
        var dayStart = DayStartUtc(nowUtc);
        var bookings = db.Meetings.AsNoTracking().Where(m => m.Status != MeetingStatus.Cancelled && locations.Contains(m.Location!));

        var started = await bookings.Where(m => m.StartAt <= windowOpen && m.EndAt > dayStart).OrderByDescending(m => m.StartAt)
            .Select(m => new { m.Location, Booking = new Booking(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, null) }).ToListAsync(ct);
        var ahead = await bookings.Where(m => m.StartAt > windowOpen).GroupBy(m => m.Location)
            .Select(g => g.OrderBy(m => m.StartAt).Select(m => new { m.Location, m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId }).First())
            .ToListAsync(ct);
        // An older claim cannot belong to a booking of today; if it still does, the room takes the locked path below.
        var recent = dayStart.AddDays(-1);
        var claims = await db.MeetingRoomOwnerships.AsNoTracking().Where(x => x.WindowStartAt >= recent)
            .OrderByDescending(x => x.WindowStartAt).ThenByDescending(x => x.ClaimedAt).ThenByDescending(x => x.Id)
            .Select(x => new { x.RoomKey, x.MeetingId }).ToListAsync(ct);

        var result = new Dictionary<string, (Booking? Current, Booking? Next)>();
        foreach (var (key, loc) in rooms)
        {
            var latest = started.FirstOrDefault(x => x.Location == loc)?.Booking;
            var next = ahead.FirstOrDefault(x => x.Location == loc) is { } n ? new Booking(n.Id, n.Title, n.StartAt, n.EndAt, n.OrganizerId, null) : null;
            var current = latest is not null && (nowUtc < latest.EndAt
                || (Overruns(latest, nowUtc, occupancy(key)) && !await TakenSinceAsync(db, loc, latest, windowOpen, ct))) ? latest : null;
            result[key] = current is null || claims.FirstOrDefault(x => x.RoomKey == key)?.MeetingId == current.MeetingId
                ? (current, next)
                : await BookingsAsync(db, key, nowUtc, occupancy(key), ct);
        }
        return result;
    }

    /// After its EndAt a booking keeps the room only while people have stayed in it without a break, for at most
    /// <see cref="MaxOverrun"/>.
    public static bool Overruns(Booking b, DateTime nowUtc, RoomOccupancy occupancy) =>
        nowUtc >= b.EndAt && occupancy.Occupied && occupancy.LastEmptyAtUtc < b.EndAt && nowUtc < b.EndAt + MaxOverrun;

    /// Today's local (office, Asia/Jakarta) midnight in UTC.
    public static DateTime DayStartUtc(DateTime nowUtc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), Office);
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local.Date, DateTimeKind.Unspecified), Office);
    }

    private static TimeZoneInfo OfficeZone()
    {
        foreach (var id in new[] { "Asia/Jakarta", "SE Asia Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        return TimeZoneInfo.CreateCustomTimeZone("WIB", TimeSpan.FromHours(7), "WIB", "WIB");
    }

    /// When <paramref name="b"/> takes the room: its StartAt − 10 min. People of the booking before it who are not
    /// allowed in this one are moved out at that moment.
    public static DateTime WindowStart(Booking b) => b.StartAt - Early;

    /// Someone who declined stays "invited": they may change their mind and walk in without a passcode (owner decision 2026-12-29).
    /// "organizer" | "invited" | "removed" (taken off the meeting: not even with the passcode) | "guest" | "outsider" for <paramref name="userId"/> in booking <paramref name="b"/>.
    public static async Task<string> RoleAsync(IPopDbContext db, Booking b, Guid userId, CancellationToken ct)
    {
        if (b.OrganizerId == userId) return "organizer";
        if (await db.MeetingAttendees.AsNoTracking().AnyAsync(a => a.MeetingId == b.MeetingId && a.UserId == userId, ct))
            return "invited";
        // Before the guest pass: a join at the same moment may still have written one.
        if (await MeetingRooms.MeetingRemovals.IsRemovedAsync(db, b.MeetingId, userId, ct)) return "removed";
        if (await db.MeetingRoomGuests.AsNoTracking().AnyAsync(g => g.MeetingId == b.MeetingId && g.UserId == userId, ct))
            return "guest";
        return "outsider";
    }

    /// <see cref="RoleAsync"/> of one person in several bookings, by meeting id, in at most three queries.
    public static async Task<Dictionary<Guid, string>> RolesAsync(IPopDbContext db, IEnumerable<Booking> bookings, Guid userId, CancellationToken ct)
    {
        var roles = new Dictionary<Guid, string>();
        foreach (var b in bookings) roles[b.MeetingId] = b.OrganizerId == userId ? "organizer" : "outsider";
        List<Guid> Open() => [.. roles.Where(r => r.Value == "outsider").Select(r => r.Key)];
        async Task SetAsync(IQueryable<Guid> meetings, string role) { foreach (var id in await meetings.ToListAsync(ct)) roles[id] = role; }

        if (Open() is { Count: > 0 } asked)
            await SetAsync(db.MeetingAttendees.AsNoTracking()
                .Where(a => asked.Contains(a.MeetingId) && a.UserId == userId).Select(a => a.MeetingId), "invited");
        if (Open() is { Count: > 0 } notInvited)
            await SetAsync(db.MeetingRemovedAttendees.AsNoTracking()
                .Where(x => notInvited.Contains(x.MeetingId) && x.UserId == userId).Select(x => x.MeetingId), "removed");
        if (Open() is { Count: > 0 } rest)
            await SetAsync(db.MeetingRoomGuests.AsNoTracking()
                .Where(g => rest.Contains(g.MeetingId) && g.UserId == userId).Select(g => g.MeetingId), "guest");
        return roles;
    }

    public static bool MayEnter(string role) => role is "organizer" or "invited" or "guest";
}
