using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications.Push;

/// Which devices may get a push right now: the account is usable and the sign-in the device registered with is still alive.
/// A sign-in without "Keep me signed in" lives as long as its tab. The page says when it closes; silence alone is never read
/// as "closed", because a sleeping, frozen or discarded tab is silent too.
public static class PushSessions
{
    /// After the page said it closes: long enough for a reload or coming back.
    public static readonly TimeSpan AfterTabClosed = TimeSpan.FromMinutes(15);

    // How long a sign-in without "Keep me signed in" may be silent, with no "closed" from the page. Two separate values; null = no
    // limit, until sign-out or the sign-in is over. PROVISIONAL: proposed by BIGIS 2026-12-23, the owner has not decided yet.

    /// Browser: from then on a push is shown only if the service worker still sees an iPop tab, which a tab the browser discarded
    /// to save memory is not. A browser that was restarted (crash, power cut) is recognised at once, without this limit.
    public static readonly TimeSpan? BrowserSilentLimit = TimeSpan.FromHours(12);

    /// Android app: in the background it is silent for as long as nobody opens it, and it has no tab that closes.
    public static readonly TimeSpan? AndroidSilentLimit = null;

    /// An open tab renews its sign-in every 15 minutes; later than this the service worker is asked whether it is still there.
    private static readonly TimeSpan AskAfter = TimeSpan.FromMinutes(20);

    /// PushPayload.TabCheck: "report" = say whether a tab is open, show the push either way; "require" = show it only if one is.
    public const string Report = "report", Require = "require";

    public readonly record struct Device(Guid Id, Guid UserId, string Endpoint, Guid? SessionFamilyId, DateTime LastSeenAt)
    {
        public static Device Of(PushSubscription s) => new(s.Id, s.UserId, s.Endpoint, s.SessionFamilyId, s.LastSeenAt);
    }

    /// The devices that may get a push, each with its TabCheck (null = nothing to check).
    public static async Task<Dictionary<Guid, string?>> LiveAsync(IPopDbContext db, IReadOnlyCollection<Device> devices, DateTime now, CancellationToken ct)
    {
        var live = new Dictionary<Guid, string?>();
        if (devices.Count == 0) return live;
        var users = devices.Select(d => d.UserId).Distinct().ToList();
        var adminLock = now.AddDays(1);   // AccessTokenGuard.IsAdminLock: the lock after wrong passwords lasts minutes and ends no session
        var sessions = (await db.AuthSessions.AsNoTracking()
                .Where(s => users.Contains(s.UserId) && s.RevokedAt == null && s.ExpiresAt > now
                    && s.User.IsActive && (s.User.LockedUntil == null || s.User.LockedUntil <= adminLock))
                .Select(s => new { s.UserId, s.FamilyId, s.UntilTabCloses, s.TabClosedAt, s.CreatedAt }).ToListAsync(ct))
            .ToLookup(s => s.UserId);

        foreach (var d in devices)
        {
            // Registered before sign-ins were recorded: it goes with any live sign-in of the person until iPop is next opened there.
            if (d.SessionFamilyId is not { } family) { if (sessions[d.UserId].Any()) live[d.Id] = null; continue; }
            if (sessions[d.UserId].Where(s => s.FamilyId == family).MaxBy(s => s.CreatedAt) is not { } session) continue;
            if (!session.UntilTabCloses) { live[d.Id] = null; continue; }
            var silent = now - (session.CreatedAt > d.LastSeenAt ? session.CreatedAt : d.LastSeenAt);
            if (NativePush.IsNative(d.Endpoint)) { if (!(silent >= AndroidSilentLimit)) live[d.Id] = null; continue; }

            if (session.TabClosedAt is { } closed && now - closed >= AfterTabClosed) continue;
            live[d.Id] = silent >= BrowserSilentLimit ? Require : silent >= AskAfter ? Report : null;
        }
        return live;
    }

    /// The page (or the service worker, for another iPop tab that stays) says the tab of this sign-in closed or is open.
    public static Task ReportTabAsync(IPopDbContext db, Guid family, bool open, DateTime now, CancellationToken ct) =>
        db.AuthSessions.Where(s => s.FamilyId == family && s.UntilTabCloses && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.TabClosedAt, open ? null : now), ct);

    /// The service worker answers a push's TabCheck. An open tab counts as a sign of life. No tab ends the sign-in's push when the
    /// browser was restarted since (gone) or after the silent limit; before that the tab may just be discarded.
    public static async Task ReportDeliveryAsync(IPopDbContext db, Guid deliveryId, bool open, bool gone, DateTime now, CancellationToken ct)
    {
        var since = now.AddHours(-24);
        var sub = await db.PushDeliveries.Where(d => d.Id == deliveryId && d.CreatedAt >= since)
            .Join(db.PushSubscriptions, d => d.SubscriptionId, s => s.Id, (d, s) => s).AsNoTracking().FirstOrDefaultAsync(ct);
        if (sub?.SessionFamilyId is not { } family) return;
        if (open)
            await db.PushSubscriptions.Where(s => s.Id == sub.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAt, now), ct);
        else if (gone || (await LiveAsync(db, [Device.Of(sub)], now, ct)).GetValueOrDefault(sub.Id) == Require)
            await ReportTabAsync(db, family, open: false, now - AfterTabClosed, ct);
    }
}
