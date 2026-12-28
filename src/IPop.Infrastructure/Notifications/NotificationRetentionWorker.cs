using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications;

/// <summary>
/// Background worker to purge expired notifications and deliveries (v6 retention requirement).
/// Done, read and failed notifications go 90 days after that, unread ones 180 days after they arrived, read chat history and
/// missed calls after 30 days, along with any parent requests that no longer have deliveries.
/// </summary>
public class NotificationRetentionWorker(
    IServiceScopeFactory scopes,
    ILogger<NotificationRetentionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public const int SessionRetentionDays = 30;
    public const int ChatHistoryRetentionDays = 30;
    public const int ReadRetentionDays = 90, UnreadRetentionDays = 180;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunPurgeAsync(stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunPurgeAsync(stoppingToken);   // never throws: a failed run is logged and retried next day
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("NotificationRetentionWorker stopped gracefully.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error in NotificationRetentionWorker.");
        }
    }

    public async Task<int> RunPurgeAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return 0;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();

            var now = DateTime.UtcNow;
            var (cutoff, unreadCutoff) = (now.AddDays(-ReadRetentionDays), now.AddDays(-UnreadRetentionDays));

            var deletedDeliveries = await db.NotificationDeliveries.Where(d => d.DoneAt != null && d.DoneAt < cutoff).ExecuteDeleteAsync(ct);
            // Read, but still in Needs action (a mail to sign): it keeps the unread term.
            var waiting = db.NotificationDeliveries.Where(NotificationViews.NeedsOpen(now));
            deletedDeliveries += await db.NotificationDeliveries
                .Where(d => d.DoneAt == null && (d.Status == "read" || d.Status == "acknowledged" || d.Status == "failed")
                            && (d.ReadAt ?? d.DeliveredAt ?? d.UpdatedAt) < cutoff && !waiting.Any(w => w.Id == d.Id))
                .ExecuteDeleteAsync(ct);
            // Whatever is left of 180 days ago was never opened or never finished (most rows on prod are broadcasts like that).
            deletedDeliveries += await db.NotificationDeliveries
                .Where(d => d.DoneAt == null && (d.DeliveredAt ?? d.UpdatedAt) < unreadCutoff && (d.ReadAt == null || d.ReadAt < cutoff)
                            && (d.SnoozedUntil == null || d.SnoozedUntil < now))
                .ExecuteDeleteAsync(ct);

            // Chat history rows ("Ursula · 3 new messages") and missed calls: read ones go after 30 days — the
            // messages and call history themselves stay in /chat and /calls.
            var chatCutoff = DateTime.UtcNow.AddDays(-ChatHistoryRetentionDays);
            deletedDeliveries += await db.NotificationDeliveries
                .Where(d => (d.Request.EventType == ChatHistoryNotifications.EventType || d.Request.EventType == MissedCallNotifications.EventType)
                            && (d.Status == "read" || d.Status == "acknowledged")
                            && (d.ReadAt != null ? d.ReadAt < chatCutoff : d.UpdatedAt < chatCutoff))
                .ExecuteDeleteAsync(ct);
            await db.NotificationRequests
                .Where(r => (r.EventType == ChatHistoryNotifications.EventType || r.EventType == MissedCallNotifications.EventType)
                            && r.UpdatedAt < chatCutoff && !db.NotificationDeliveries.Any(d => d.RequestId == r.Id))
                .ExecuteDeleteAsync(ct);

            // Sign-in sessions: every refresh rotates into a new row and nothing removed the old ones (64,749 rows on
            // prod, 63,248 revoked), yet the access-token guard queries this table on every request. Rows revoked or
            // expired more than 30 days ago are no longer needed (the newest row per user stays: Admin "last sign-in", and announcements skip accounts without any).
            var sessionCutoff = DateTime.UtcNow.AddDays(-SessionRetentionDays);
            var deletedSessions = await db.AuthSessions
                .Where(s => (s.RevokedAt != null && s.RevokedAt < sessionCutoff) || s.ExpiresAt < sessionCutoff)
                .Where(s => db.AuthSessions.Any(n => n.UserId == s.UserId && n.CreatedAt > s.CreatedAt))
                .ExecuteDeleteAsync(ct);

            // Delete orphan requests that have no remaining deliveries and are older than cutoff
            var deletedRequests = await db.NotificationRequests
                .Where(r => r.AcceptedAt < cutoff && !db.NotificationDeliveries.Any(d => d.RequestId == r.Id))
                .ExecuteDeleteAsync(ct);

            if (deletedDeliveries > 0 || deletedRequests > 0 || deletedSessions > 0)
            {
                logger.LogInformation("Retention purge completed: {Deliveries} deliveries, {Requests} requests, {Sessions} sessions deleted.",
                    deletedDeliveries, deletedRequests, deletedSessions);
            }

            return deletedDeliveries + deletedRequests + deletedSessions;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Notification retention purge failed.");
            return 0;
        }
    }
}
