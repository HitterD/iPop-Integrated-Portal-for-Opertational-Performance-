using IPop.Application.Hall;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.MeetingRooms;

/// Runs after schema migration and before requests/workers: passcodes and Meeting IDs of hall bookings that are not over.
/// Does not rewrite old notifications or log codes.
public static class RoomPasswordBackfill
{
    public static async Task<int> RunAsync(IPopDbContext db, DateTime nowUtc, CancellationToken ct, ILogger? log = null)
    {
        var rows = await db.Meetings.AsNoTracking().Where(m => m.Status != MeetingStatus.Cancelled && m.EndAt > nowUtc)
            .Select(m => new { m.Id, m.Location, m.RoomPassword, m.MeetingCode }).ToListAsync(ct);
        var count = 0;
        foreach (var row in rows.Where(m => HallBooking.RoomKey(m.Location) is not null && string.IsNullOrWhiteSpace(m.RoomPassword)))
        {
            // Conditional update makes concurrent startup passes idempotent without overwriting a regenerated code.
            count += await db.Meetings.Where(m => m.Id == row.Id && m.RoomPassword == row.RoomPassword
                && m.Status != MeetingStatus.Cancelled && m.EndAt > nowUtc)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.RoomPassword, RoomPasswords.New()), ct);
        }
        log?.LogInformation("Backfilled passwords for {Count} eligible hall bookings", count);
        // Meeting IDs (Meeting rooms 10) for bookings the migration did not reach: SQLite, or rows an older API wrote
        // during the rollout. Conditional on still being empty; a clash with the unique index just leaves it for the next pass.
        var codes = 0;
        foreach (var row in rows.Where(m => HallBooking.RoomKey(m.Location) is not null && m.MeetingCode is null))
        {
            var code = MeetingCodes.New();
            if (await db.Meetings.AnyAsync(m => m.MeetingCode == code, ct)) continue;
            try
            {
                codes += await db.Meetings.Where(m => m.Id == row.Id && m.MeetingCode == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.MeetingCode, code), ct);
            }
            catch (Exception e) when (e is DbUpdateException or System.Data.Common.DbException) { log?.LogWarning(e, "Meeting ID backfill skipped one booking"); }
        }
        log?.LogInformation("Backfilled Meeting IDs for {Count} hall bookings", codes);
        return count;
    }
}
