using IPop.Application.Calls;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Calls;

/// Office rule (owner, 2026-10-01 / 2026-12-17): a NIK is for admins only and is never sent to anyone else.
/// Every call room that leaves the server (REST response or /hubs/calls broadcast) goes through here, shaped for
/// the person who receives it: an admin gets it as is; everyone else gets their OWN NIK only (older clients find
/// "me" by it) and "" for every other participant: never null, because older clients key a Dictionary by it
/// (GroupMedia.GetValueOrDefault(p.Nik) throws on a null key), the same convention as ToRoom's `p.User?.Nik ?? ""`.
/// Clients key people by UserId and draw photos from PhotoId.
public static class CallPrivacy
{
    /// The room as this viewer may see it.
    public static CallRoomDto ForViewer(CallRoomDto room, Guid viewerId, bool admin) => admin ? room : room with
    {
        Participants = room.Participants.Select(p => p.UserId == viewerId ? p : p with { Nik = "" }).ToList(),
    };

    /// Which of these users are admins (one query). No database = nobody (the safe side).
    public static async Task<HashSet<Guid>> AdminsAsync(IPopDbContext? db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        if (db is null || list.Count == 0) return [];
        return (await db.UserRoles.AsNoTracking()
            .Where(ur => list.Contains(ur.UserId) && ur.Role.Name == "Admin")
            .Select(ur => ur.UserId).Distinct().ToListAsync(ct)).ToHashSet();
    }

    /// The room for the caller of a REST endpoint.
    public static async Task<CallRoomDto> ForViewerAsync(IPopDbContext db, CallRoomDto room, Guid viewerId, CancellationToken ct) =>
        ForViewer(room, viewerId, (await AdminsAsync(db, [viewerId], ct)).Contains(viewerId));

    /// callStateChanged to each target's hub group, each shaped for that person.
    public static async Task SendAsync(IHubContext<CallHub> hub, IPopDbContext? db, CallRoomDto room,
        IEnumerable<Guid> targets, CancellationToken ct)
    {
        var list = targets.Distinct().ToList();
        var admins = await AdminsAsync(db, list, ct);
        foreach (var uid in list)
            await hub.Clients.Group($"user:{uid}").SendAsync("callStateChanged", ForViewer(room, uid, admins.Contains(uid)), ct);
    }
}
