using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications;

/// Done and the other actions on whole groups. A group is put away, and comes back, as one.
public static class NotificationGroupActions
{
    public const int MaxKeys = 200;
    public static readonly string[] All = ["done", "undone", "read", "unread", "snooze", "unsnooze", "delete"];

    /// Returns how many notifications changed. Nothing newer than <paramref name="upTo"/> is touched: news that arrived after the
    /// person looked stays as it is. <paramref name="eventType"/>: only this kind of news in the group (null = all of it).
    public static async Task<int> ApplyAsync(IPopDbContext db, Guid userId, string action, IReadOnlyCollection<string> keys, DateTime? upTo, DateTime? until, DateTime now, CancellationToken ct,
        string? eventType = null)
    {
        var rows = db.NotificationDeliveries.Where(d => d.UserId == userId).WithKeys(keys);
        if (eventType is not null) rows = rows.Where(d => d.Request.EventType == eventType);
        if (upTo is { } seen)
        {
            seen = seen.Kind == DateTimeKind.Local ? seen.ToUniversalTime() : DateTime.SpecifyKind(seen, DateTimeKind.Utc);
            rows = rows.Where(d => (d.DeliveredAt ?? d.UpdatedAt) <= seen);
        }
        switch (action)
        {
            // Status and ReadAt stay, so taking Done back restores exactly what was there.
            case "done":
                return await rows.Where(d => d.DoneAt == null).ExecuteUpdateAsync(s => s.SetProperty(d => d.DoneAt, now), ct);
            case "undone":
                return await rows.Where(d => d.DoneAt != null).ExecuteUpdateAsync(s => s.SetProperty(d => d.DoneAt, (DateTime?)null), ct);
            case "read":
                return await rows.Where(NotificationViews.Unread).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, NotificationStatus.Read)
                    .SetProperty(d => d.ReadAt, d => d.ReadAt ?? now).SetProperty(d => d.UpdatedAt, now), ct);
            case "unread":
                // Only the newest one of each: the group is unread again, not "12 new".
                var newest = (await rows.Select(d => new { d.Id, d.TargetKey, d.RequestId, At = d.DeliveredAt ?? d.UpdatedAt }).ToListAsync(ct))
                    .GroupBy(d => NotificationGroupQuery.KeyOf(d.TargetKey, d.RequestId)).Select(g => g.OrderByDescending(d => d.At).ThenByDescending(d => d.RequestId).First().Id).ToList();
                await rows.Where(d => d.DoneAt != null).ExecuteUpdateAsync(s => s.SetProperty(d => d.DoneAt, (DateTime?)null), ct);
                return await db.NotificationDeliveries.Where(d => d.UserId == userId && newest.Contains(d.Id)).ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.Status, NotificationStatus.Delivered).SetProperty(d => d.ReadAt, (DateTime?)null).SetProperty(d => d.UpdatedAt, now), ct);
            case "snooze":
                return await rows.Where(d => d.DoneAt == null).ExecuteUpdateAsync(s => s.SetProperty(d => d.SnoozedUntil, until), ct);
            case "unsnooze":
                return await rows.Where(d => d.SnoozedUntil != null).ExecuteUpdateAsync(s => s.SetProperty(d => d.SnoozedUntil, (DateTime?)null), ct);
            case "delete":
                return await rows.ExecuteDeleteAsync(ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown action.");
        }
    }

    /// There is news about something these people had put away: the rest of the group comes back with it, read, so only the
    /// news counts as new. What it waited for stays closed: Done closed it. The news is already saved and must still be sent, so
    /// a failure here is logged and the old rows simply stay in Done.
    public static async Task BringBackAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds, string? targetKey, Guid newsRequestId, ILogger? log, CancellationToken ct)
    {
        if (targetKey is null || userIds.Count == 0) return;
        try
        {
            var now = DateTime.UtcNow;
            await db.NotificationDeliveries.Where(d => userIds.Contains(d.UserId) && d.TargetKey == targetKey && d.DoneAt != null && d.RequestId != newsRequestId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.NeedsResolvedAt, d => d.Needs == null ? null : d.NeedsResolvedAt ?? d.DoneAt)
                    .SetProperty(d => d.Status, d => d.Status == NotificationStatus.Acknowledged ? NotificationStatus.Acknowledged : NotificationStatus.Read)
                    .SetProperty(d => d.ReadAt, d => d.ReadAt ?? now)
                    .SetProperty(d => d.DoneAt, (DateTime?)null)
                    .SetProperty(d => d.UpdatedAt, now), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log?.LogWarning(ex, "Bringing back {TargetKey} from Done failed; the news itself is sent.", targetKey);
        }
    }
}
