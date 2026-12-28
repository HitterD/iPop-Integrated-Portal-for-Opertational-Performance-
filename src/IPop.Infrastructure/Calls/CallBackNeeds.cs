using IPop.Application.Calls;
using IPop.Application.Notifications;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Calls;

/// "Needs action" of a missed call (key call:{id of the missed call}): it ends when the person calls back, answered or not.
/// A group call is called back in its group, any other call by calling the one who started it. Opening Recents closes nothing.
public static class CallBackNeeds
{
    /// <paramref name="me"/> just placed <paramref name="call"/>. After the commit; never fails the call.
    public static Task CalledAsync(IPopDbContext db, INotificationNeeds? needs, CallRoomDto call, Guid me, ILogger? log) =>
        NeedsHelper.QuietlyAsync(log, "call back", async () =>
        {
            var since = DateTime.UtcNow - NotificationRules.MissedCallFor;   // older ones wait for nothing any more
            var missed = db.CallHistories.AsNoTracking()
                .Where(h => h.PerformerId == me && h.Direction == "incoming" && h.Result == "missed" && h.EndedAt >= since);
            var others = call.Participants.Where(p => p.UserId != me).Select(p => p.UserId).ToList();
            missed = call.Kind == CallKind.Group
                ? missed.Where(h => h.Call.Kind == CallKind.Group && h.Call.ChatRoomId == call.ChatRoomId)
                : missed.Where(h => h.Call.Kind != CallKind.Group && others.Contains(h.Call.CreatorId));
            var keys = (await missed.Select(h => h.CallId).Distinct().ToListAsync()).Select(id => NotificationTargetKey.For("call", id)).ToList();
            await NeedsHelper.ResolveAsync(db, needs, [me], keys, NotificationNeed.Call);
        });

    /// The missed-call row is written a moment after the call ends: did <paramref name="me"/> call back in between?
    public static Task<bool> CalledSinceAsync(IPopDbContext db, CallRoomDto missed, Guid me, CancellationToken ct)
    {
        var rang = missed.Participants.FirstOrDefault(p => p.UserId == me)?.JoinedAt ?? missed.StartedAt;
        var mine = db.CallRooms.AsNoTracking().Where(r => r.CreatorId == me && r.StartedAt > rang);
        return missed.Kind == CallKind.Group
            ? mine.AnyAsync(r => r.Kind == CallKind.Group && r.ChatRoomId == missed.ChatRoomId, ct)
            : mine.AnyAsync(r => r.Kind != CallKind.Group && r.Participants.Any(p => p.UserId == missed.CreatorId), ct);
    }
}
