using IPop.Api.Calls;
using IPop.Api.Endpoints;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Meetings;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.MeetingRooms;

/// Sends the rings of <see cref="MeetingRings"/> to people's open iPop tabs (/hubs/calls) and wakes the push for closed ones.
/// The one place rings go out and end. A ring that fails never fails the invitation it belongs to.
public sealed class MeetingRingSignal(IPopDbContext db, MeetingRings rings, IHubContext<CallHub> hub, PushQueue push, IRealtime realtime,
    ILogger<MeetingRingSignal> log, INotificationNeeds? needs = null) : IMeetingRingAnswers
{
    /// Rings the newly invited of a meeting that is running; anything else is only a notification. Call it BEFORE publishing
    /// meeting.invited: the invitation's own toast then waits for the ring. Returns who was rung.
    public static async Task<IReadOnlyCollection<Guid>> RingAsync(HttpContext http, Guid? meetingId, Guid inviter,
        IReadOnlyCollection<Guid> invited, CancellationToken ct) =>
        meetingId is { } id && invited.Count > 0 && Of(http) is { } signal ? await signal.RingAsync(id, inviter, invited, ct) : [];

    /// A person got into a room by any way (room, link, meeting): their ring for that booking is answered.
    public static Task JoinedAsync(HttpContext http, Guid userId, MeetingRoomJoinResult join, CancellationToken ct) =>
        join.Join is { } j && (http.RequestServices.GetService<MeetingRoomMedia>() ?? MeetingRoomMedia.Default).Parse(j.LiveKitRoom) is { } room
            && Of(http) is { } signal ? signal.InAsync(userId, room.MeetingId, ct) : Task.CompletedTask;

    /// Null in tests that do not ring.
    private static MeetingRingSignal? Of(HttpContext http) => http.RequestServices.GetService<MeetingRingSignal>();

    private async Task<IReadOnlyCollection<Guid>> RingAsync(Guid meetingId, Guid inviter, IReadOnlyCollection<Guid> invited, CancellationToken ct)
    {
        try
        {
            var rung = await rings.StartAsync(meetingId, inviter, invited, ct);
            if (rung.Count == 0) return [];
            push.Notify();
            await Task.WhenAll(rung.Select(r => hub.Clients.Group($"user:{r.UserId}").SendAsync(MeetingRingEvents.Ring, r.Ring, ct)));
            return rung.Select(r => r.UserId).ToList();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Meeting {Meeting}: ringing {Count} people failed; they have the notification.", meetingId, invited.Count);
            db.ChangeTracker.Clear();
            return [];
        }
    }

    /// The person answered outside the ring card (Notifications, Calls, Calendar, mail, the Notifier): nobody rings on for it.
    public static Task RepliedAsync(HttpContext http, Guid userId, Guid meetingId, bool declined, CancellationToken ct) =>
        Of(http) is { } signal ? signal.SettleAsync(userId, meetingId, declined ? MeetingRingEvents.Declined : MeetingRingEvents.Replied, ct) : Task.CompletedTask;

    /// The person's browser is connected to the meeting: who had not answered yet has now said yes (any other answer stays),
    /// and the invitation is dealt with on every device. A join that never connected does not come here.
    public async Task EnteredAsync(Guid userId, Guid meetingId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var accepted = await db.MeetingAttendees.Where(a => a.MeetingId == meetingId && a.UserId == userId && a.RsvpStatus == "pending")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RsvpStatus, "accept").SetProperty(a => a.RespondedAt, now).SetProperty(a => a.RespondedById, (Guid?)null), ct);
        await MeetingNeeds.SettledAsync(db, needs, realtime, meetingId, userId, log);
        push.Notify();
        if (accepted > 0) await MeetingEndpoints.NotifyMeetingChangedAsync(db, realtime, meetingId, [userId], ct);
    }

    private Task InAsync(Guid userId, Guid meetingId, CancellationToken ct) => SettleAsync(userId, meetingId, MeetingRingEvents.Joined, ct);

    /// Also without an open ring: the banner of a ring they missed closes on every device.
    private async Task SettleAsync(Guid userId, Guid meetingId, string reason, CancellationToken ct)
    {
        try
        {
            var ended = await rings.EndAsync(userId, meetingId, reason, ct);
            await TellAsync(ended, ct);
            if (ended.Count == 0) await hub.Clients.Group($"user:{userId}").SendAsync(MeetingRingEvents.Ended, new MeetingRingEndedDto(Guid.Empty, meetingId, reason), ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e, "Meeting {Meeting}: closing a ring failed", meetingId); }
    }

    /// Answered on one device: the card closes on the others, and whoever invited hears about a "no".
    public async Task EndAsync(Guid userId, Guid meetingId, string reason, CancellationToken ct)
    {
        try { await TellAsync(await rings.EndAsync(userId, meetingId, reason, ct), ct); }
        catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e, "Meeting {Meeting}: closing a ring failed", meetingId); }
    }

    private async Task TellAsync(IReadOnlyList<IPop.Core.Entities.MeetingRingRow> ended, CancellationToken ct)
    {
        if (ended.Count == 0) return;
        push.Notify();
        foreach (var r in ended)
            await hub.Clients.Group($"user:{r.UserId}").SendAsync(MeetingRingEvents.Ended, new MeetingRingEndedDto(r.Id, r.MeetingId, r.EndReason ?? ""), ct);
        foreach (var r in ended.Where(r => r.EndReason == MeetingRingEvents.Declined).DistinctBy(r => (r.InvitedById, r.UserId)))
        {
            var name = await db.Users.AsNoTracking().Where(u => u.Id == r.UserId).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? "";
            await hub.Clients.Group($"user:{r.InvitedById}").SendAsync(MeetingRingEvents.Answered, new MeetingRingAnsweredDto(r.MeetingId, r.UserId, name, r.EndReason!), ct);
        }
    }

    /// Decline on the card: "can't go". They may still join later without a passcode.
    public async Task DeclineMeetingAsync(Guid userId, Guid meetingId, CancellationToken ct)
    {
        var answered = await MeetingEndpoints.ApplyRsvpAsync(db, meetingId, userId, "decline", null, ct);
        // The answer is saved: from here on a browser that closes must not leave the other devices ringing.
        await SettleAsync(userId, meetingId, MeetingRingEvents.Declined, CancellationToken.None);
        if (answered != MeetingEndpoints.RsvpResult.Applied) return;   // taken off the meeting meanwhile
        await MeetingNeeds.SettledAsync(db, needs, realtime, meetingId, userId, log);
        push.Notify();
        await MeetingEndpoints.NotifyMeetingChangedAsync(db, realtime, meetingId, [userId], ct);
    }

    /// Decline on the push toast (the token is already checked). Late is fine, twice changes nothing.
    public async Task DeclineAsync(Guid ringId, Guid userId, CancellationToken ct)
    {
        var ring = await db.MeetingRings.FirstOrDefaultAsync(r => r.Id == ringId && r.UserId == userId, ct);
        if (ring is null || ring.EndReason is not null) return;
        if (ring.ExpiresAt > DateTime.UtcNow) { await DeclineMeetingAsync(userId, ring.MeetingId, ct); return; }
        // Missed, answered from the toast that was still on screen.
        (ring.EndedAt, ring.EndReason) = (DateTime.UtcNow, MeetingRingEvents.Declined);
        PushDispatcher.StageMeetingRing(db, ring.Id);
        await db.SaveChangesAsync(ct);
        await DeclineMeetingAsync(userId, ring.MeetingId, ct);
        await TellAsync([ring], ct);
    }
}
