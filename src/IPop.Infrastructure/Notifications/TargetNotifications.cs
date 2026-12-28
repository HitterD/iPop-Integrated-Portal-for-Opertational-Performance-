using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

/// Takes one person's notifications about one thing out of their inbox (they may no longer open it).
public static class TargetNotifications
{
    /// Stages the removal of this user's copies whose event starts with the prefix and whose link is the target, with or
    /// without a query (?p=...) or, for a target that is itself a query (/calendar?event=...), more of it (&date=...). The caller saves, so it commits together with the change that took the access away.
    /// The request stays: other people received it too. Toasts still on that person's screens are closed (NotificationCleanup).
    public static async Task<int> StageRemoveForUserAsync(IPopDbContext db, Guid userId, string eventPrefix, string targetUrl, CancellationToken ct)
    {
        var (withQuery, withMore) = (targetUrl + "?", targetUrl + "&");
        var rows = await db.NotificationDeliveries.Include(d => d.Request)
            .Where(d => d.UserId == userId && d.Request.EventType.StartsWith(eventPrefix)
                && (d.Request.TargetUrl == targetUrl || d.Request.TargetUrl!.StartsWith(withQuery) || d.Request.TargetUrl!.StartsWith(withMore)))
            .ToListAsync(ct);
        db.NotificationDeliveries.RemoveRange(rows);
        var recent = rows.Where(d => (d.DeliveredAt ?? d.CreatedAt) > DateTime.UtcNow - NotificationCleanup.ToastLife).ToList();
        // Every toast of a chat shares the room's tag; the others have one each.
        if (Push.PushDispatcher.ChatRoomOf(targetUrl) is { } room) { if (recent.Count > 0) NotificationCleanup.StageClose(db, [userId], $"chat:{room}", room); }
        else foreach (var d in recent) NotificationCleanup.StageClose(db, [userId], $"notif:{d.RequestId:N}", d.RequestId);
        return rows.Count;
    }

    /// Saves; an inbox copy that somebody else deleted at the same moment is skipped instead of failing everything saved
    /// with it. Any other conflict still throws. A failed save is rolled back as a whole, so the next try is complete too.
    public static async Task SaveSkippingDeletedAsync(IPopDbContext db, CancellationToken ct)
    {
        while (true)
        {
            try { await db.SaveChangesAsync(ct); return; }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is NotificationDelivery or NotificationRequest))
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
