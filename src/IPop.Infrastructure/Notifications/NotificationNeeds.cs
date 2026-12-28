using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications;

public sealed class NotificationNeeds(IPopDbContext db, ILogger<NotificationNeeds> log, IRealtime? realtime = null) : INotificationNeeds
{
    public Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, CancellationToken ct) =>
        ResolveCoreAsync(userIds, targetKey, needs, null, ct);

    public Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime createdUpTo, CancellationToken ct) =>
        ResolveCoreAsync(userIds, targetKey, needs, createdUpTo.Kind == DateTimeKind.Local ? createdUpTo.ToUniversalTime() : DateTime.SpecifyKind(createdUpTo, DateTimeKind.Utc), ct);

    private Task ResolveCoreAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? createdUpTo, CancellationToken ct) =>
        ChangeAsync("resolve", userIds, targetKey, needs, async () =>
        {
            var now = DateTime.UtcNow;
            var rows = db.NotificationDeliveries.Where(d => userIds.Contains(d.UserId) && d.TargetKey == targetKey
                && d.Needs == needs && d.NeedsResolvedAt == null);
            if (createdUpTo is { } limit) rows = rows.Where(d => d.CreatedAt <= limit);
            var people = await rows.Select(d => d.UserId).Distinct().ToListAsync(ct);
            if (people.Count > 0)
                await rows.ExecuteUpdateAsync(s => s.SetProperty(d => d.NeedsResolvedAt, now).SetProperty(d => d.UpdatedAt, now), ct);
            return people;
        }, ct);

    public Task RequireAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? until, CancellationToken ct) =>
        ChangeAsync("require", userIds, targetKey, needs, async () =>
        {
            var now = DateTime.UtcNow;
            var rows = db.NotificationDeliveries.Where(d => userIds.Contains(d.UserId) && d.TargetKey == targetKey && d.NeedsResolvedAt == null
                && (d.Needs == null || d.Needs == NotificationNeed.Urgent || (d.Needs == needs && d.NeedsUntil != until)));
            var people = await rows.Select(d => d.UserId).Distinct().ToListAsync(ct);
            if (people.Count > 0)
                await rows.ExecuteUpdateAsync(s => s.SetProperty(d => d.Needs, needs).SetProperty(d => d.NeedsUntil, until)
                    .SetProperty(d => d.UpdatedAt, now), ct);
            return people;
        }, ct);

    private async Task ChangeAsync(string what, IReadOnlyCollection<Guid> userIds, string targetKey, string needs, Func<Task<List<Guid>>> change, CancellationToken ct)
    {
        if (userIds.Count == 0 || string.IsNullOrEmpty(targetKey)) return;
        try
        {
            if (!NotificationNeed.IsKnown(needs)) throw new ArgumentException($"Unknown need \"{needs}\".", nameof(needs));
            var people = await change();
            if (people.Count == 0 || realtime is null) return;
            var niks = await db.Users.AsNoTracking().Where(u => people.Contains(u.Id)).Select(u => u.Nik).ToListAsync(ct);
            await realtime.ToUsersAsync(niks, RealtimeEvents.NotificationsChanged, ct: ct);
        }
        catch (Exception ex)
        {
            // What the person did is already saved; the notification can still be closed with Done.
            log.LogWarning(ex, "Notification needs: {What} {Needs} for {TargetKey} failed ({Count} user(s)).", what, needs, targetKey, userIds.Count);
        }
    }
}
