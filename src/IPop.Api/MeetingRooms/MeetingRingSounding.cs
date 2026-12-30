using IPop.Api.Calls;
using IPop.Api.Endpoints;
using IPop.Application.MeetingRooms;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.MeetingRooms;

/// The iPop Notifier says that it is sounding a meeting ring right now (every 2 seconds, once more when it stops), and this
/// person's open tabs hear it: the one on the same PC stays silent meanwhile (MeetingRingSound). Nothing is stored.
public static class MeetingRingSounding
{
    /// <paramref name="Reason"/> with Sounding false: dismissed | failed | ended.
    public record Report(string? DeviceKey, bool Sounding, string? Reason = null);

    /// 404 = not my ring, over, or not my PC: the Notifier stops telling and sounds on.
    public static async Task<IResult> TellAsync(Guid ringId, Report report, HttpContext http, IPopDbContext db, IHubContext<CallHub> hub, CancellationToken ct)
    {
        if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(report.DeviceKey)) return Results.BadRequest();
        var now = DateTime.UtcNow;
        var device = await db.NotifierDevices.AsNoTracking().Where(d => d.UserId == me && d.DeviceKey == report.DeviceKey
                && db.MeetingRings.Any(r => r.Id == ringId && r.UserId == me && r.EndedAt == null && r.ExpiresAt > now))
            .Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct);
        if (device is not { } id) return Results.NotFound();
        var reason = report.Sounding ? null : report.Reason is MeetingRingEvents.SoundDismissed or MeetingRingEvents.SoundFailed ? report.Reason : MeetingRingEvents.SoundEnded;
        await hub.Clients.Group($"user:{me}").SendAsync(MeetingRingEvents.Sounding, new MeetingRingSoundingDto(ringId, id, report.Sounding, reason), ct);
        return Results.NoContent();
    }
}
