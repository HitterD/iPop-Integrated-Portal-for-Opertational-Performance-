using IPop.Core.Presence;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Presence;

/// Away/offline are derived from heartbeat age, so a user who stops beating changes
/// status without any request firing. This sweep recomputes effective statuses and
/// broadcasts only actual changes (spec: same worker pattern as HrisSyncWorker).
/// Calendar leave (#206) rides the same loop: the everyone-on-leave read is cached for a minute and keyed by UTC hour, so
/// a leave starting or ending at someone's local midnight shows within about a minute and a half, and a calendar write
/// kicks the sweep at once (<see cref="PresenceSweepSignal"/>).
public class PresenceSweepWorker(
    IServiceScopeFactory scopes, PresenceBroadcaster presence, ILogger<PresenceSweepWorker> log, PresenceSweepSignal? signal = null)
    : BackgroundService
{
    /// Well under OfflineAfter so a silent user (computer asleep, network gone) turns "off"
    /// within ~2.5 minutes; closed tabs are faster via PresenceConnections.
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (signal is null) await Task.Delay(Interval, stoppingToken);
                else await signal.WaitAsync(Interval, stoppingToken);
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
                var leave = scope.ServiceProvider.GetService<ICalendarLeaveService>();
                await SweepOnceAsync(db, leave, presence, DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log.LogError(ex, "Presence sweep failed; will retry next interval.");
            }
        }
    }

    /// One pass: expire timed Busy, recompute everyone (with the leave overlay), broadcast what changed.
    public static async Task SweepOnceAsync(IPopDbContext db, ICalendarLeaveService? leave, PresenceBroadcaster presence,
        DateTime now, CancellationToken ct)
    {
        // A timed Busy that ran out is automatic again, for every reader of the row.
        await db.Users
            .Where(u => u.PresenceManualStatus == "busy" && u.PresenceBusyUntilUtc != null && u.PresenceBusyUntilUtc <= now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PresenceManualStatus, (string?)null)
                .SetProperty(u => u.PresenceBusyUntilUtc, (DateTime?)null), ct);

        var users = await db.Users.AsNoTracking()
            .Where(u => u.IsActive)
            .Select(u => new { u.Id, u.Nik, u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceIsIdle })
            .ToListAsync(ct);
        var onLeave = await LeavePresence.EveryoneAsync(leave, ct);

        foreach (var u in users)
        {
            var status = PresenceStatus.ComputeStatusWithLeave(u.PresenceLastSeenAt, u.PresenceManualStatus, now, u.PresenceIsIdle,
                onLeave.For(u.Id).OnLeave);
            if (presence.Track(u.Nik, status, announceFirst: false))
                await presence.BroadcastAsync(u.Nik, u.Id, status, ct);
        }
    }
}
