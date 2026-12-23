using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications;

/// Notifications from before the Focus columns get their target key, and memos and invitations that are still open get their
/// Needs action. Runs at every start and only fills what is empty, so several servers or a restart half-way do no harm.
/// It also closes memos and invitations that were answered before their module reported it (INotificationNeeds).
public sealed class NotificationFocusBackfill(IServiceScopeFactory scopes, ILogger<NotificationFocusBackfill> logger) : BackgroundService
{
    private const int Batch = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // After NotificationLinkBackfill (15 s), which may still turn "/mail" into a link that names the mail.
            await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
            var keys = await KeysAsync(db, stoppingToken);
            var needs = await MemosAsync(db, DateTime.UtcNow, stoppingToken) + await InvitationsAsync(db, DateTime.UtcNow, stoppingToken);
            if (keys + needs > 0) logger.LogInformation("Notification backfill: {Keys} target key(s), {Needs} needed action(s) filled in or closed.", keys, needs);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogWarning(ex, "Notification backfill stopped; it goes on at the next start."); }
    }

    public static async Task<int> KeysAsync(IPopDbContext db, CancellationToken ct)
    {
        var (changed, after) = (0, Guid.Empty);
        while (true)
        {
            var from = after;
            var requests = await db.NotificationRequests.AsNoTracking()
                .Where(r => r.Id.CompareTo(from) > 0 && r.TargetUrl != null && r.Deliveries.Any(d => d.TargetKey == null))
                .OrderBy(r => r.Id).Take(Batch).Select(r => new { r.Id, r.TargetUrl, r.EventType, r.IdempotencyKey }).ToListAsync(ct);
            foreach (var same in requests.GroupBy(r => r.EventType == MissedCallNotifications.EventType ? CallKeyOf(r.IdempotencyKey) : NotificationTargetKey.Of(r.TargetUrl)))
            {
                if (same.Key is not { } key) continue;
                var ids = same.Select(r => r.Id).ToList();
                changed += await db.NotificationDeliveries.Where(d => ids.Contains(d.RequestId) && d.TargetKey == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.TargetKey, key), ct);
            }
            if (requests.Count < Batch) return changed;
            after = requests[^1].Id;
        }
    }

    /// "call-missed-{call}-{person}" (MissedCallNotifications.KeyOf): the link does not name the call.
    private static string? CallKeyOf(string idempotencyKey) =>
        idempotencyKey.Split('-') is ["call", "missed", var call, _] && Guid.TryParseExact(call, "N", out var id) ? NotificationTargetKey.For("call", id) : null;

    /// Only recent memos and recent notifications start waiting here. An old memo published again tells people with a new
    /// notification, which carries its own Needs action; its old ones must not come back for thousands of people at a restart.
    public static readonly TimeSpan MemoWindow = TimeSpan.FromDays(30);

    public static async Task<int> MemosAsync(IPopDbContext db, DateTime now, CancellationToken ct)
    {
        var since = now - MemoWindow;
        string[] events = ["memo.mandatory", "memo.reminder"];
        var changed = 0;
        foreach (var post in await db.NewsPosts.AsNoTracking().Where(p => p.RequiresAcknowledgement && p.Status == "published").Select(p => new { p.Id, p.PublishedAt }).ToListAsync(ct))
        {
            var id = post.Id;
            var key = NotificationTargetKey.For("news", id);
            var rows = db.NotificationDeliveries.Where(d => d.TargetKey == key && d.NeedsResolvedAt == null && events.Contains(d.Request.EventType));
            if (post.PublishedAt >= since)
                changed += await rows.Where(d => d.Needs == null && d.CreatedAt >= since && !db.NewsAcknowledgements.Any(a => a.NewsPostId == id && a.UserId == d.UserId))
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.Needs, NotificationNeed.Ack), ct);
            changed += await rows.Where(d => d.Needs == NotificationNeed.Ack && db.NewsAcknowledgements.Any(a => a.NewsPostId == id && a.UserId == d.UserId))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.NeedsResolvedAt, now), ct);
        }
        return changed;
    }

    public static async Task<int> InvitationsAsync(IPopDbContext db, DateTime now, CancellationToken ct)
    {
        var changed = 0;
        var meetings = await db.Meetings.AsNoTracking().Where(m => m.EndAt > now)
            .Select(m => new { m.Id, m.EndAt, m.SourceMailId, Cancelled = m.Status == MeetingStatus.Cancelled }).ToListAsync(ct);
        foreach (var m in meetings)
        {
            // An invitation came from Calls, from Calendar (its event) or as a mail.
            var keys = (await db.CalendarEvents.AsNoTracking().Where(e => e.MeetingId == m.Id).Select(e => e.Id).ToListAsync(ct))
                .Select(e => NotificationTargetKey.For("event", e)).Append(NotificationTargetKey.For("meeting", m.Id)).ToList();
            var mail = m.SourceMailId is { } mailId ? NotificationTargetKey.For("mail", mailId) : null;
            var people = await db.MeetingAttendees.AsNoTracking().Where(a => a.MeetingId == m.Id).Select(a => a.UserId).ToListAsync(ct);   // finds the rows by (UserId, TargetKey)
            var rows = db.NotificationDeliveries.Where(d => people.Contains(d.UserId) && d.NeedsResolvedAt == null
                && ((keys.Contains(d.TargetKey!) && d.Request.EventType == "meeting.invited") || (mail != null && d.TargetKey == mail && d.Request.EventType == "mail.new")));
            var end = m.EndAt;
            if (!m.Cancelled)
                changed += await rows.Where(d => d.Needs == null && db.MeetingAttendees.Any(a => a.MeetingId == m.Id && a.UserId == d.UserId && a.RsvpStatus == "pending"))
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.Needs, NotificationNeed.Rsvp).SetProperty(d => d.NeedsUntil, end), ct);
            changed += await rows.Where(d => d.Needs == NotificationNeed.Rsvp
                    && (m.Cancelled || db.MeetingAttendees.Any(a => a.MeetingId == m.Id && a.UserId == d.UserId && a.RsvpStatus != "pending")))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.NeedsResolvedAt, now), ct);
        }
        return changed;
    }
}
