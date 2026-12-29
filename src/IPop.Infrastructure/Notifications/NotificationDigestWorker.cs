using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications;

/// The 08:00 and 13:00 summary of what stayed quiet (DigestSlots). Not a line in the list: a push and a hub event. Registered
/// only with Workers:Outbound.
public sealed class NotificationDigestWorker(IServiceScopeFactory scopes, INotificationRealtimeBroadcaster live, PushQueue push, ILogger<NotificationDigestWorker> log) : BackgroundService
{
    /// The first summary ever looks back this far, enough for a weekend.
    public static readonly TimeSpan LookBack = TimeSpan.FromDays(4);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var sent = await RunAsync(scope.ServiceProvider.GetRequiredService<IPopDbContext>(), live, push, DateTime.UtcNow, log, stoppingToken);
                    if (sent > 0) log.LogInformation("Notification summary sent to {Count} person(s).", sent);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Notification summary failed; trying again in a minute."); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// One pass. Returns how many people got a summary.
    public static async Task<int> RunAsync(IPopDbContext db, INotificationRealtimeBroadcaster live, PushQueue push, DateTime now, ILogger log, CancellationToken ct)
    {
        // Whose clock says it is time? Most minutes: nobody's.
        var open = new Dictionary<string, DateTime>();
        foreach (var id in await db.Users.AsNoTracking().Where(u => u.IsActive).Select(u => u.TimeZoneId ?? "").Distinct().ToListAsync(ct))
            if (DigestSlots.Open(now, NotificationQuiet.ZoneOf(id)) is { } start) open[id] = start;
        if (open.Count == 0) return 0;

        var (zones, oldest) = (open.Keys.ToList(), now - LookBack);
        var rows = await db.NotificationDeliveries.AsNoTracking()
            .Where(NotificationViews.Active(now)).Where(NotificationViews.Unread)
            .Where(d => d.QuietReason != null && NotificationQuiet.InSummary.Contains(d.QuietReason) && d.DeliveredAt != null && d.DeliveredAt > oldest && d.DeliveredAt <= now
                && d.User.IsActive && zones.Contains(d.User.TimeZoneId ?? ""))
            .Select(d => new { d.UserId, Zone = d.User.TimeZoneId ?? "", At = d.DeliveredAt!.Value, d.Request.EventType, d.Request.TargetUrl }).ToListAsync(ct);
        var seen = await SeenMentionsAsync(db, rows.Where(r => r.EventType == "chat.mention").Select(r => (r.UserId, r.TargetUrl)).ToList(), ct);
        rows.RemoveAll(r => PushDispatcher.JumpOf(r.TargetUrl) is { } message && seen.Contains((r.UserId, message)));
        if (rows.Count == 0) return 0;

        // Something must have been waiting when the slot began. Otherwise one mail held back at 08:05 would pop up as a summary
        // at 08:06; it belongs to the next one.
        var waiting = rows.GroupBy(r => r.UserId).Where(g => g.Any(r => r.At <= open[r.Zone])).ToDictionary(g => g.Key, g => (Slot: open[g.First().Zone], Rows: g.ToList()));
        var people = waiting.Keys.ToList();
        var prefs = await db.NotificationPreferences.AsNoTracking().Where(p => people.Contains(p.UserId)).ToDictionaryAsync(p => p.UserId, ct);
        var due = people.Where(u => prefs.GetValueOrDefault(u)?.LastDigestAt is not { } last || last < waiting[u].Slot).ToList();
        var held = await NotificationQuiet.HeldAsync(db, due, now, ct);   // they get it once they are back, within the hour

        var sent = 0;
        foreach (var user in due.Where(u => !held.Contains(u)))
        {
            var pref = prefs.GetValueOrDefault(user);
            var (slot, all) = waiting[user];
            // Muted since: the person does not want to hear about these.
            var muted = (pref?.MutedTypes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var mine = all.Where(r => (pref?.LastDigestAt is not { } last || r.At > last)
                && !NotificationCategory.IsMuted(muted, r.EventType, r.TargetUrl, NotificationGatewayService.ClassifyEventType(r.EventType))).ToList();
            if (!mine.Any(r => r.At <= slot)) continue;   // also after leaving out what was in the last summary or is muted now
            var digest = new NotificationDigest(now, mine.Count, mine.GroupBy(r => NotificationCategory.Of(r.EventType, r.TargetUrl)).ToDictionary(g => g.Key, g => g.Count()));
            try
            {
                if (!await ClaimAsync(db, user, digest, slot, now, ct)) continue;   // another server was first
                sent++;
                await live.DigestAsync(user, digest, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Notification summary for user {UserId} failed ({Error}).", user, ex.GetType().Name);
            }
            finally { db.ChangeTracker.Clear(); }
        }
        if (sent > 0) push.Notify();
        return sent;
    }

    /// Reading the chat does not mark the mention's own line as read (that is for the list), but it is no news any more. Read: the
    /// same as in ChatMentionNeeds, in its thread or by the room's read position.
    private static async Task<HashSet<(Guid User, Guid Message)>> SeenMentionsAsync(IPopDbContext db, List<(Guid User, string? Url)> mentions, CancellationToken ct)
    {
        var messages = mentions.Select(m => PushDispatcher.JumpOf(m.Url)).OfType<Guid>().Distinct().ToList();
        if (messages.Count == 0) return [];
        var people = mentions.Select(m => m.User).Distinct().ToList();
        return (await db.ChatMentions.AsNoTracking()
            .Where(m => messages.Contains(m.MessageId) && people.Contains(m.UserId) && (m.ReadAt != null
                || db.ChatRoomUserSettings.Any(s => s.UserId == m.UserId && s.RoomId == m.Message.RoomId && s.LastReadMessageAt >= m.Message.CreatedAt)))
            .Select(m => new { m.UserId, m.MessageId }).ToListAsync(ct)).Select(m => (m.UserId, m.MessageId)).ToHashSet();
    }

    /// Takes the slot for this person and queues the push in one transaction, so it goes out once and is not lost.
    private static async Task<bool> ClaimAsync(IPopDbContext db, Guid user, NotificationDigest digest, DateTime slot, DateTime now, CancellationToken ct)
    {
        await NotificationPreferenceRows.GetOrAddAsync(db, user, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.NotificationPreferences.Where(p => p.UserId == user && (p.LastDigestAt == null || p.LastDigestAt < slot))
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.LastDigestAt, now), ct) == 0) return false;
        PushQueue.Add(db, PushDispatcher.DigestKind, null, [user], title: digest.Title + "\n" + digest.Body);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
