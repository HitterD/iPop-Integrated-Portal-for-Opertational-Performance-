using IPop.Application.Hall;
using System.Text.Json;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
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

        admin.MapPut("/{key}/details", async (string key, DetailsRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var (status, error, saved) = await SaveAsync(db, key, req, http.User.FindFirst("nik")?.Value,
                http.Connection.RemoteIpAddress?.ToString(), ct);
            return status switch
            {
                404 => Results.NotFound(),
                400 => Results.Json(new { code = error!.Value.Code, message = error.Value.Message }, statusCode: 400),
                _ => Results.Ok(saved),
            };
        });
        return admin;
    }

    /// Saves one room's seats and facilities and writes an AuditLog row ("meetingroom.details", like the other admin
    /// setters). Status 404 unknown room, 400 invalid (nothing saved, nothing audited), 200 saved.
    public static async Task<(int Status, (string Code, string Message)? Error, RoomDetailsDto? Saved)> SaveAsync(
        IPopDbContext db, string key, DetailsRequest req, string? actorNik, string? ip, CancellationToken ct)
    {
        var room = await db.HallRooms.FirstOrDefaultAsync(r => r.Key == key, ct);
        if (room is null) return (404, null, null);
        if (Validate(req, room.Capacity) is { } error) return (400, error, null);
        room.Seats = req.Seats;
        room.Facilities = RoomFacilities.Store(req.Facilities);
        var saved = new RoomDetailsDto(room.Key, room.Name, room.Seats, RoomFacilities.Parse(room.Facilities));
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(), ActorNik = actorNik, Action = "meetingroom.details", Entity = "HallRoom", EntityId = room.Key,
            DetailJson = JsonSerializer.Serialize(new { seats = saved.Seats, facilities = saved.Facilities }),
            IpAddress = ip, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        return (200, null, saved);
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
