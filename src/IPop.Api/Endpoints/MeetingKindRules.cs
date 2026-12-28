using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// The one set of kind and room-range rules for every meeting write (meeting scheduling v3 §1): which kind a request
/// becomes, which place and link it keeps, and the room booking limits. Shared by MeetingEndpoints and CalendarEndpoints.
public static class MeetingKindRules
{
    /// The kind a DTO reports: the stored one, else the inference rule (rows written before the MeetingKind migration
    /// reached them, e.g. by an older binary during a rollout).
    public static string? KindOf(string? kind, string? location, bool hasAttendees) =>
        MeetingKind.Of(kind, location, hasAttendees);

    /// The hall room key ("kalosi") of a room meeting, else null.
    public static string? RoomKeyOf(string? kind, string? location, bool hasAttendees) =>
        KindOf(kind, location, hasAttendees) == MeetingKind.Room ? IPop.Application.Hall.HallBooking.RoomKey(location) : null;

    public enum KindResult { Ok, InvalidKind, RoomRequired }

    /// v3 room booking limits (<see cref="RoomBookingRules.Validate"/>) in <paramref name="userId"/>'s time zone; null = allowed.
    /// <paramref name="nowUtc"/>: when the booking is made (tests seeding a booking that is already running); default now.
    /// <paramref name="seriesFirstUtc"/>: a later date of a series is within 60 days when the series' first date is.
    public static async Task<string?> RoomRangeAsync(IPopDbContext db, Guid userId, DateTime startUtc, DateTime endUtc, bool keepsStart,
        CancellationToken ct, DateTime? nowUtc = null, DateTime? seriesFirstUtc = null)
    {
        var tz = RoomBookingRules.ResolveZone(await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.TimeZoneId).FirstOrDefaultAsync(ct));
        var now = nowUtc ?? DateTime.UtcNow;
        var bad = RoomBookingRules.Validate(startUtc, endUtc, now, tz, keepsStart);
        if (bad == RoomBookingRules.TooFar && seriesFirstUtc is { } first)
            bad = RoomBookingRules.Validate(first, first + (endUtc - startUtc), now, tz);
        return bad;
    }

    /// The one kind rule for every meeting write (v3 §1). <paramref name="kind"/> null = infer from the place.
    /// voice: an explicit voice kind sets the place to "Online · iPop Meeting" and drops any link; room: the place must
    /// be an SJA Hall room; a hall-room place is always a room (the location stays the room key, v2 rules are frozen),
    /// so an in-person kind there becomes room; event: stays event (never inferred to voice or in person) and keeps the
    /// typed place and the external link. <paramref name="location"/> must already be cleaned and normalised.
    public static (KindResult Result, string? Kind, string? Location, string? Link) ResolveKind(string? kind, string? location, string? link,
        bool hasAttendees)
    {
        if (kind is not null && !MeetingKind.IsValid(kind)) return (KindResult.InvalidKind, null, location, link);
        var hall = IPop.Application.Hall.HallBooking.RoomKey(location) is not null;
        var k = kind ?? MeetingKind.Infer(location, hasAttendees);
        if (k == MeetingKind.Voice && kind is not null) return (KindResult.Ok, k, MeetingKind.OnlineLocation, null);
        // A room that is closed cannot be the place of any event: as plain text it would skip the double-booking check.
        if (IPop.Application.Hall.HallBooking.IsClosedRoom(location)) return (KindResult.RoomRequired, null, location, link);
        if (k == MeetingKind.Room && !hall) return (KindResult.RoomRequired, null, location, link);
        if (k is MeetingKind.InPerson or MeetingKind.Event && hall) k = MeetingKind.Room;
        return (KindResult.Ok, k, location, link);
    }

    public static IResult KindError(KindResult r) => r switch
    {
        KindResult.InvalidKind => Results.Json(new { code = "invalid_kind", message = "Choose an event, a group call, a meeting room or in person." }, statusCode: 400),
        _ => Results.Json(new { code = "room_required", message = "Choose a meeting room." }, statusCode: 400),
    };
}
