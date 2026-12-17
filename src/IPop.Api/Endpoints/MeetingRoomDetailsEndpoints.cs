using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Calls clarity §4: Admin → Meeting rooms → Seats and facilities. GET /api/admin/meeting-rooms/details lists the five
/// rooms; PUT /api/admin/meeting-rooms/{key}/details saves one (seats 1–capacity or null, known facility codes only).
public static class MeetingRoomDetailsEndpoints
{
    public record DetailsRequest(int? Seats, IReadOnlyList<string>? Facilities);

    public static RouteGroupBuilder MapRoomDetails(this RouteGroupBuilder admin)
    {
        admin.MapGet("/details", async (IPopDbContext db, CancellationToken ct) =>
            Results.Ok(await ListAsync(db, ct)));

        admin.MapPut("/{key}/details", async (string key, DetailsRequest req, IPopDbContext db, CancellationToken ct) =>
        {
            var room = await db.HallRooms.FirstOrDefaultAsync(r => r.Key == key, ct);
            if (room is null) return Results.NotFound();
            if (Validate(req, room.Capacity) is { } error)
                return Results.Json(new { code = error.Code, message = error.Message }, statusCode: 400);
            room.Seats = req.Seats;
            room.Facilities = RoomFacilities.Store(req.Facilities);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new RoomDetailsDto(room.Key, room.Name, room.Seats, RoomFacilities.Parse(room.Facilities)));
        });
        return admin;
    }

    public static async Task<List<RoomDetailsDto>> ListAsync(IPopDbContext db, CancellationToken ct) =>
        (await db.HallRooms.AsNoTracking().OrderBy(r => r.SortOrder).ToListAsync(ct))
            .Select(r => new RoomDetailsDto(r.Key, r.Name, r.Seats, RoomFacilities.Parse(r.Facilities))).ToList();

    /// Null when the request can be saved. Seats: empty, or 1 to the room's capacity (the 20-person meeting limit).
    public static (string Code, string Message)? Validate(DetailsRequest req, int capacity)
    {
        var max = capacity > 0 ? capacity : HallLimits.RoomCapacity;
        if (req.Seats is { } s && (s < 1 || s > max)) return ("invalid_seats", $"Use 1 to {max} seats, or leave it empty.");
        if (!RoomFacilities.AllKnown(req.Facilities)) return ("invalid_facilities", "Unknown facility.");
        return null;
    }
}
