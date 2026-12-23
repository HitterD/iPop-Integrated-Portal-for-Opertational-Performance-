using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

public static class NotificationPreferenceRows
{
    /// This person's settings row, tracked; made (and saved) with the defaults when there is none yet. Two first saves at the
    /// same moment both get the one row that won, instead of one of them failing on the unique key.
    public static async Task<NotificationPreference> GetOrAddAsync(IPopDbContext db, Guid userId, CancellationToken ct)
    {
        if (await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == userId, ct) is { } mine) return mine;
        var row = new NotificationPreference { Id = Guid.NewGuid(), UserId = userId, UpdatedAt = DateTime.UtcNow };
        db.NotificationPreferences.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateException)
        {
            db.Entry(row).State = EntityState.Detached;
            if (await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == userId, ct) is { } theirs) return theirs;
            throw;
        }
    }
}
