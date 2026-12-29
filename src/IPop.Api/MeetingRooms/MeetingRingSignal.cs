using IPop.Api.Calls;
using IPop.Application.MeetingRooms;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.MeetingRooms;

/// Sends the rings of <see cref="MeetingRings"/> to people's open iPop tabs (/hubs/calls). The one place rings go out and end:
/// push to phones and closed browsers hooks in here. A ring that fails never fails the invitation it belongs to.
public static class MeetingRingSignal
{
    /// Rings the newly invited of a meeting that is running; anything else is only a notification. Returns who was rung.
    public static async Task<IReadOnlyCollection<Guid>> RingAsync(HttpContext http, Guid? meetingId, Guid inviter,
        IReadOnlyCollection<Guid> invited, CancellationToken ct)
    {
        if (meetingId is not { } id || invited.Count == 0 || http.RequestServices.GetService<MeetingRings>() is not { } rings) return [];
        try
        {
            var rung = await rings.StartAsync(id, inviter, invited, ct);
            if (http.RequestServices.GetService<IHubContext<CallHub>>() is { } hub)
                await Task.WhenAll(rung.Select(r => hub.Clients.Group($"user:{r.UserId}").SendAsync(MeetingRingEvents.Ring, r.Ring, ct)));
            return rung.Select(r => r.UserId).ToList();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log(http)?.LogWarning(e, "Meeting {Meeting}: ringing {Count} people failed; they have the notification.", id, invited.Count);
            http.RequestServices.GetService<IPopDbContext>()?.ChangeTracker.Clear();
            return [];
        }
    }

    /// A person got into a room by any way (room, link, meeting): their ring for that booking is answered.
    public static Task JoinedAsync(HttpContext http, Guid userId, MeetingRoomJoinResult join, CancellationToken ct) =>
        join.Join is { } j && (http.RequestServices.GetService<MeetingRoomMedia>() ?? MeetingRoomMedia.Default).Parse(j.LiveKitRoom) is { } room
            ? EndAsync(http, userId, room.MeetingId, MeetingRingEvents.Joined, ct) : Task.CompletedTask;

    /// Joined or declined on one device: the card closes on the others, and whoever invited hears about a "no".
    public static async Task EndAsync(HttpContext http, Guid userId, Guid meetingId, string reason, CancellationToken ct)
    {
        if (http.RequestServices.GetService<MeetingRings>() is not { } rings) return;
        try
        {
            var ended = await rings.EndAsync(userId, meetingId, reason, ct);
            if (ended.Count == 0 || http.RequestServices.GetService<IHubContext<CallHub>>() is not { } hub) return;
            foreach (var r in ended)
                await hub.Clients.Group($"user:{userId}").SendAsync(MeetingRingEvents.Ended, new MeetingRingEndedDto(r.Id, meetingId, reason), ct);
            if (reason != MeetingRingEvents.Declined) return;
            var db = http.RequestServices.GetRequiredService<IPopDbContext>();
            var name = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? "";
            foreach (var by in ended.Select(r => r.InvitedById).Distinct())
                await hub.Clients.Group($"user:{by}").SendAsync(MeetingRingEvents.Answered, new MeetingRingAnsweredDto(meetingId, userId, name, reason), ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { Log(http)?.LogWarning(e, "Meeting {Meeting}: closing a ring failed", meetingId); }
    }

    private static ILogger? Log(HttpContext http) => http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("IPop.Api.MeetingRooms.Rings");
}
