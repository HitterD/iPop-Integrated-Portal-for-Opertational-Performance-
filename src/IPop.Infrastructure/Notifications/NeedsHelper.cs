using IPop.Application.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications;

/// For modules that close one thing under several target keys (Calls, Calendar).
public static class NeedsHelper
{
    /// Resolves only the keys that still wait for one of these people: a series has up to 100 dates but one invitation.
    public static async Task ResolveAsync(IPopDbContext db, INotificationNeeds? needs, IReadOnlyCollection<Guid> people, IReadOnlyCollection<string> keys, string need)
    {
        if (needs is null || people.Count == 0 || keys.Count == 0) return;
        var open = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => people.Contains(d.UserId) && d.Needs == need && d.NeedsResolvedAt == null && d.TargetKey != null && keys.Contains(d.TargetKey))
            .Select(d => d.TargetKey!).Distinct().ToListAsync();
        foreach (var key in open) await needs.ResolveAsync(people, key, need, CancellationToken.None);
    }

    /// What the person did is already saved: finding out what to close may fail, but only into the log.
    public static async Task QuietlyAsync(ILogger? log, string what, Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex) { log?.LogWarning(ex, "Needs action not updated ({What}); the change itself was saved.", what); }
    }
}
