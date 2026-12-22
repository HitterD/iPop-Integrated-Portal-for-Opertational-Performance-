using IPop.Application.Hall;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.MeetingRooms;

/// Runs at API startup. With MeetingRooms:TenRooms on it adds the HallRooms rows of rooms 6–10 that are missing; with it off it
/// does nothing. Not a migration: see IPopDbContext.OpenHallRooms. Rows stay when the switch goes off again (hidden by the
/// query filter), so an admin's seats and facilities survive.
public static class HallRoomRows
{
    public static async Task<int> EnsureAsync(IPopDbContext db, CancellationToken ct, ILogger? log = null)
    {
        if (!HallBooking.TenRoomsOpen) return 0;
        var have = await db.HallRooms.IgnoreQueryFilters().AsNoTracking().Select(r => r.Key).ToListAsync(ct);
        var missing = HallBooking.All.Select((r, i) => new HallRoom
        {
            Id = Guid.Parse($"5a11a000-0000-4000-8000-{i + 1:D12}"), Key = r.Key, Name = r.Name, Capacity = HallLimits.RoomCapacity, SortOrder = i + 1,
        }).Where(r => !have.Contains(r.Key)).ToList();
        if (missing.Count == 0) return 0;
        db.HallRooms.AddRange(missing);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e)
        {
            db.ChangeTracker.Clear();
            var now = await db.HallRooms.IgnoreQueryFilters().AsNoTracking().Select(r => r.Key).ToListAsync(ct);
            // Another API replica starting at the same moment may have added them first; anything else is a real failure. The
            // API still starts: the rooms without a row are just not listed.
            if (missing.All(r => now.Contains(r.Key))) log?.LogInformation("Hall rooms were added by another instance");
            else log?.LogWarning(e, "Hall rooms could not be added: {Rooms}", string.Join(", ", missing.Select(r => r.Key).Except(now)));
            return 0;
        }
        log?.LogInformation("Added {Count} hall rooms", missing.Count);
        return missing.Count;
    }
}
