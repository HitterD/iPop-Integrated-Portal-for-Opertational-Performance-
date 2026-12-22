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
}
