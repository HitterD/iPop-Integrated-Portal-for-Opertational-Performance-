using IPop.Application.Calls;
using IPop.Core.Entities;
using IPop.Core.Presence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications.Push;

/// Calls: one ring per invited person and ring start, a "close" once they are no longer invited, and the toast's Answer/Decline token.
public sealed partial class PushDispatcher
{
    private async Task ExpandCallAsync(PushJob job, DateTime now, CancellationToken ct)
    {
        if (job.RefId is not { } callId) return;
        var room = await LoadCallAsync(callId, ct);
        if (room is null) return;
        var invited = Invited(room, now);

        // Earlier rings/closes of this call, per user and ring start.
        var history = await db.PushDeliveries.AsNoTracking()
            .Where(d => d.Job.Kind == "call" && d.Job.RefId == callId)
            .Select(d => new { d.UserId, d.Kind, d.Key }).Distinct().ToListAsync(ct);
        var rung = history.Where(h => h.Kind == "call").Select(h => (h.UserId, h.Key)).ToHashSet();
        var closed = history.Where(h => h.Kind == "close").Select(h => (h.UserId, h.Key)).ToHashSet();

        var plan = new List<(Guid UserId, string Kind, string Key, DateTime Expires)>();
        foreach (var (u, since) in invited)
        {
            var key = since.Ticks.ToString();
            if (!rung.Contains((u, key))) plan.Add((u, "call", key, since + CallRingTimeout));
        }
        // Close a ring once the user is no longer invited. A re-invite replaces the toast via the same tag,
        // so no close is sent while any ring of theirs is live (it would dismiss the new one).
        foreach (var (u, key) in rung)
            if (!closed.Contains((u, key)) && !invited.ContainsKey(u))
                plan.Add((u, "close", key!, now + TimeSpan.FromHours(12)));
        plan.RemoveAll(p => p.Expires <= now);
        if (plan.Count == 0) return;

        var users = plan.Select(p => p.UserId).Distinct().ToList();
        var subs = await db.PushSubscriptions.AsNoTracking().Where(s => users.Contains(s.UserId))
            .Select(s => new { s.Id, s.UserId, s.Endpoint, s.Label, s.SessionFamilyId, s.LastSeenAt }).ToListAsync(ct);
        var live = await PushSessions.LiveAsync(db, subs.ConvertAll(s => new PushSessions.Device(s.Id, s.UserId, s.Endpoint, s.SessionFamilyId, s.LastSeenAt)), now, ct);
        // A "close" still goes everywhere: it only takes a ringing toast away.
        var nativeUsers = subs.Where(s => NativePush.IsNative(s.Endpoint) && live.ContainsKey(s.Id)).Select(s => s.UserId).ToHashSet();
        foreach (var p in plan)
        foreach (var s in subs.Where(s => s.UserId == p.UserId && Deliverable(s.Endpoint) && (p.Kind == "close" || live.ContainsKey(s.Id))
                     && !(nativeUsers.Contains(s.UserId) && IsAndroidBrowser(s.Endpoint, s.Label))))
            db.PushDeliveries.Add(NewDelivery(job, s.Id, s.UserId, s.Endpoint, p.Kind, p.Key, p.Expires, now));
    }

    private static TimeSpan CallRingTimeout => IPop.Infrastructure.Calls.CallService.RingTimeout;

    /// Invited users of a live call and their ring start; empty once the call is over.
    internal static Dictionary<Guid, DateTime> Invited(CallRoomDto room, DateTime now)
    {
        var live = room.Status == CallStatus.Ringing || (CallKind.IsLiveKit(room.Kind) && room.Status == CallStatus.Active);
        return live
            ? room.Participants.Where(p => p.Status == CallParticipantStatus.Invited && p.UserId != room.CreatorId && p.JoinedAt is not null)
                .ToDictionary(p => p.UserId, p => p.JoinedAt!.Value)
            : [];
    }

    /// The ring toast, only while this exact ring is still live; closes always go out.
    private PushPayload? CallPayload(CallRoomDto? room, PushDelivery row, DateTime now)
    {
        if (room is null) return null;
        var tag = $"call:{room.Id}";
        if (row.Kind == "close") return new PushPayload("close", "", "", null, tag);
        if (!Invited(room, now).TryGetValue(row.UserId, out var since) || since.Ticks.ToString() != row.Key) return null;
        var token = dataProtection.CreateProtector(CallActionPurpose).ToTimeLimitedDataProtector()
            .Protect($"{room.Id:N}|{row.UserId:N}", CallActionLifetime);
        if (InviteText(room, row.UserId) is { } invite)
            return new PushPayload("call", invite.Title, invite.Body, "/calls", tag, RequireInteraction: true, CallId: room.Id, ActionToken: token,
                Sender: room.Participants.FirstOrDefault(p => p.UserId == room.CreatorId)?.Name);
        var caller = room.Participants.FirstOrDefault(p => p.UserId == room.CreatorId)?.Name ?? "Someone";
        var isGroup = room.Kind == CallKind.Group;
        return new PushPayload("call", isGroup ? $"Group call · {room.Title ?? "Group"}" : $"Incoming call · {caller}",
            isGroup ? $"{caller} started a group call" : "iPop voice call", "/calls", tag,
            RequireInteraction: true, CallId: room.Id, ActionToken: token, Sender: isGroup ? room.Title ?? caller : caller);
    }

    private async Task<CallRoomDto?> LoadCallAsync(Guid callId, CancellationToken ct)
    {
        var r = await db.CallRooms.AsNoTracking().Include(c => c.Participants).ThenInclude(p => p.User).Include(c => c.ChatRoom)
            .AsSplitQuery().FirstOrDefaultAsync(c => c.Id == callId, ct);
        return r is null ? null : new CallRoomDto(r.Id, r.Kind, r.Status, null, r.CreatorId, r.StartedAt, r.EstablishedAt, r.EndedAt, r.Quality,
            r.Participants.Select(p => new CallParticipantDto(p.UserId, p.User?.Nik ?? "", p.User?.Name ?? "", p.Status,
                p.IsMuted, p.IsScreenSharing, p.LeftAt, p.JoinedAt, p.InvitedById)).ToList(),
            ChatRoomId: r.ChatRoomId, Title: r.ChatRoom?.Name);
    }

    /// Toast text for someone added to a running call ("Add person"); null for the original invitees.
    internal static (string Title, string Body)? InviteText(CallRoomDto room, Guid userId)
    {
        var me = room.Participants.FirstOrDefault(p => p.UserId == userId);
        if (me?.InvitedById is not { } by) return null;
        var inviter = room.Participants.FirstOrDefault(p => p.UserId == by)?.Name ?? "Someone";
        var others = room.Participants
            .Where(p => p.UserId != userId && p.UserId != by && p.Status == CallParticipantStatus.Accepted)
            .Select(p => p.Name).Take(3).ToList();
        var target = room.Kind == CallKind.Group ? $"the {room.Title ?? "group"} call"
            : others.Count > 0 ? "a call with " + string.Join(", ", others)
            : "a call";
        return ($"{inviter} is calling", $"{inviter} invited you to {target}");
    }

    /// Reads a toast action token back into (callId, userId); null when forged or expired.
    public static (Guid CallId, Guid UserId)? ReadCallActionToken(IDataProtectionProvider dp, string token)
    {
        try
        {
            var raw = dp.CreateProtector(CallActionPurpose).ToTimeLimitedDataProtector().Unprotect(token);
            var parts = raw.Split('|');
            return parts.Length == 2 && Guid.TryParse(parts[0], out var c) && Guid.TryParse(parts[1], out var u) ? (c, u) : null;
        }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }
}
