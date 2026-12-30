using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Notifier;

/// Has the server seen this address for someone else, or for another PC, lately? Then it does not say which PC a
/// browser is on, and the web must ring (kontrak-dering-dobel.md). Read from what is already stored: sign-ins and
/// their 15-minute refreshes, browser push registrations and Notifier heartbeats.
public static class SharedAddress
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    public static async Task<bool> IsAsync(IPopDbContext db, string address, Guid me, string myMachine, DateTime now, CancellationToken ct)
    {
        var since = now - Window;
        return await db.NotifierDevices.AnyAsync(d => d.RemoteIp == address && d.LastSeenAt >= since && (d.UserId != me || d.MachineName != myMachine), ct)
            || await db.PushSubscriptions.AnyAsync(s => s.ClientIp == address && s.UserId != me && s.LastSeenAt >= since, ct)
            || await db.AuthSessions.AnyAsync(s => s.IpAddress == address && s.UserId != me && s.CreatedAt >= since, ct);
    }
}
