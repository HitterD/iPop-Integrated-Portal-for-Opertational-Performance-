using IPop.Application.Search;
using IPop.Core.Presence;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Search;

/// "Frequently contacted" on the empty search screen (owner, item 205): the colleagues this user talked to most in the
/// last 30 days, counted from their own direct chats (messages either way) and their own call log, then topped up with
/// the most recent direct chats when that is fewer than six. Only the caller's own DMs and calls are read, so nobody
/// learns anything about other people's conversations; a DM the caller deleted for themselves does not count.
public static class FrequentContactsQuery
{
    public const int Take = 6;
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);
    /// A call says more than one chat message.
    public const int CallWeight = 3;

    /// <param name="chat">The caller may use chat (chat.read): DMs count and fill the list.</param>
    /// <param name="calls">The caller may use calls (calls.use): their call log counts.</param>
    public static async Task<List<FrequentContactDto>> TopAsync(IPopDbContext db, Guid me, bool chat, bool calls, DateTime nowUtc, CancellationToken ct)
    {
        var since = nowUtc - Window;
        var score = new Dictionary<Guid, int>();
        var lastDm = new Dictionary<Guid, DateTime>();

        if (chat)
        {
            var hidden = db.ChatRoomUserSettings
                .Where(x => x.UserId == me && x.DeletedAt != null && x.Room.LastMessageAt <= x.DeletedAt).Select(x => x.RoomId);
            var myDms = db.ChatRoomMembers
                .Where(m => m.UserId == me && m.LeftAt == null && m.Room.Type == "dm" && m.Room.IsActive && !hidden.Contains(m.RoomId))
                .Select(m => m.RoomId);
            var partners = await db.ChatRoomMembers.AsNoTracking()
                .Where(m => myDms.Contains(m.RoomId) && m.UserId != me && m.LeftAt == null)
                .Select(m => new { m.RoomId, m.UserId, m.Room.LastMessageAt })
                .ToListAsync(ct);
            var perRoom = await db.ChatMessages.AsNoTracking()
                .Where(x => myDms.Contains(x.RoomId) && x.CreatedAt >= since && !x.IsDeleted && x.Type != "system")
                .GroupBy(x => x.RoomId).Select(g => new { RoomId = g.Key, N = g.Count() })
                .ToListAsync(ct);
            var byRoom = perRoom.ToDictionary(r => r.RoomId, r => r.N);
            foreach (var p in partners)
            {
                if (byRoom.TryGetValue(p.RoomId, out var n)) score[p.UserId] = score.GetValueOrDefault(p.UserId) + n;
                if (p.LastMessageAt > lastDm.GetValueOrDefault(p.UserId)) lastDm[p.UserId] = p.LastMessageAt;
            }
        }

        if (calls)
        {
            var myCalls = db.CallHistories.Where(h => h.PerformerId == me && h.StartedAt >= since).Select(h => h.CallId);
            var perPeer = await db.CallParticipants.AsNoTracking()
                .Where(p => p.UserId != me && myCalls.Contains(p.CallId))
                .GroupBy(p => p.UserId).Select(g => new { UserId = g.Key, N = g.Select(p => p.CallId).Distinct().Count() })
                .ToListAsync(ct);
            foreach (var p in perPeer) score[p.UserId] = score.GetValueOrDefault(p.UserId) + p.N * CallWeight;
        }

        // Most contact first; the latest DM breaks ties and fills the list (people with no activity in the window).
        var order = score.Keys.Union(lastDm.Keys)
            .OrderByDescending(id => score.GetValueOrDefault(id))
            .ThenByDescending(id => lastDm.GetValueOrDefault(id))
            .ToList();
        if (order.Count == 0) return [];

        var users = await db.Users.AsNoTracking()
            .Where(u => order.Contains(u.Id) && u.IsActive && u.Id != me)
            .Select(u => new { u.Id, u.Nik, u.Name, u.PhotoPath, u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceIsIdle })
            .ToListAsync(ct);
        var admin = await PeopleViewer.CanSeeNikAsync(db, me, ct);
        var byId = users.ToDictionary(u => u.Id);
        return order.Where(byId.ContainsKey).Take(Take).Select(id =>
        {
            var u = byId[id];
            return new FrequentContactDto(u.Id, u.Name, SearchPaging.Initials(u.Name), PeopleAvatar.ColorFor(u.Nik), u.PhotoPath,
                PresenceStatus.ComputeStatus(u.PresenceLastSeenAt, u.PresenceManualStatus, nowUtc, u.PresenceIsIdle),
                PeopleViewer.LinkKey(admin, u.Id, u.Nik));
        }).ToList();
    }
}
