using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

/// Takes one person's notifications about one thing out of their inbox (they may no longer open it).
public static class TargetNotifications
{
    /// Stages the removal of this user's copies whose event starts with the prefix and whose link is the target, with or
    /// without a query (?p=...). The caller saves, so it commits together with the change that took the access away.
    /// The request stays: other people received it too.
    public static async Task<int> StageRemoveForUserAsync(IPopDbContext db, Guid userId, string eventPrefix, string targetUrl, CancellationToken ct)
    {
        var withQuery = targetUrl + "?";
        var rows = await db.NotificationDeliveries
            .Where(d => d.UserId == userId && d.Request.EventType.StartsWith(eventPrefix)
                && (d.Request.TargetUrl == targetUrl || d.Request.TargetUrl!.StartsWith(withQuery)))
            .ToListAsync(ct);
        db.NotificationDeliveries.RemoveRange(rows);
        return rows.Count;
    }

    /// Saves; an inbox copy that somebody else deleted at the same moment is skipped instead of failing everything saved
    /// with it. Any other conflict still throws. A failed save is rolled back as a whole, so the next try is complete too.
    public static async Task SaveSkippingDeletedAsync(IPopDbContext db, CancellationToken ct)
    {
        while (true)
        {
            try { await db.SaveChangesAsync(ct); return; }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is NotificationDelivery))
            {
                foreach (var e in ex.Entries)
                {
                    if (await e.GetDatabaseValuesAsync(ct) is not null) throw;
                    e.State = EntityState.Detached;   // one row fewer each round, so this ends
                }
            }
        }
    }

    /// After a failed publish: what it left unsaved must not break the next save on the same context.
    public static void ForgetUnsaved(IPopDbContext db)
    {
        foreach (var e in db.ChangeTracker.Entries().Where(e => e.Entity is NotificationRequest or NotificationDelivery or NotificationGatewayClient or PushJob).ToList())
            e.State = EntityState.Detached;
    }
}
