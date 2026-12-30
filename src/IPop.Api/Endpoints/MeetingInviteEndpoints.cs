using IPop.Api.MeetingRooms;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Meetings by id for the people they were made for: open, join, invite others, and the ring (owner decisions 5-7, 16).
/// On the /api/meeting-rooms group (signed in + calls.use).
public static class MeetingInviteEndpoints
{
    public const string RateLimitPolicy = "meeting-invite";
    public record InviteRequest(IReadOnlyList<Guid>? UserIds, bool Ring = true);
    public record RingAnswerRequest(string? Action);

    /// 20 invitations per signed-in user per minute.
    public static void AddRateLimit(RateLimiterOptions o) =>
        o.AddPolicy(RateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));

    public static RouteGroupBuilder MapMeetingInvites(this RouteGroupBuilder g)
    {
        g.MapPost("/meetings/{id:guid}/open", async (Guid id, HttpContext http, IPopDbContext db, IMeetingLinkService links, CancellationToken ct) =>
        {
            if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
            var r = await links.OpenMeetingAsync(me, id, ct);
            return r.Error is null ? Results.Ok(r.Link) : Refused(r.Error);
        });

        g.MapPost("/meetings/{id:guid}/join", async (Guid id, HttpContext http, IPopDbContext db, IMeetingLinkService links, CancellationToken ct) =>
        {
            if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
            var (check, join) = await links.JoinMeetingAsync(me, id, ct);
            if (check.Error is not null) return Refused(check.Error);
            if (join is null) return Results.Json(new { code = check.Link!.State, message = MeetingLinkEndpoints.StateMessage(check.Link.State), link = check.Link }, statusCode: 409);
            await MeetingRingSignal.JoinedAsync(http, me, join, ct);
            return MeetingRoomEndpoints.JoinResponse(join);
        });

        // My own meeting in this room, running or within the hour: links made before meetings had their own name only the room.
        g.MapGet("/{key}/mine", async (string key, HttpContext http, IPopDbContext db, IMeetingLinkService links, CancellationToken ct) =>
            await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is { } me
                ? Results.Ok(new { meetingId = await links.MineInRoomAsync(me, key, ct) }) : Results.Unauthorized());

        g.MapPost("/meetings/{id:guid}/invite", InviteAsync).RequireRateLimiting(RateLimitPolicy);

        g.MapGet("/rings", async (HttpContext http, IPopDbContext db, MeetingRings rings, CancellationToken ct) =>
            await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is { } me ? Results.Ok(await rings.LiveAsync(me, ct)) : Results.Unauthorized());

        g.MapPost("/rings/{ringId:guid}/sounding", MeetingRingSounding.TellAsync);

        // decline = "can't go" (they may still join later); join = the person is on the way in, other devices stop ringing.
        g.MapPost("/meetings/{id:guid}/ring/answer", async (Guid id, RingAnswerRequest req, HttpContext http, IPopDbContext db, MeetingRingSignal signal,
            CancellationToken ct) =>
        {
            if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
            if (req.Action == "join") await signal.EndAsync(me, id, MeetingRingEvents.Joined, ct);
            else if (req.Action == "decline") await signal.DeclineMeetingAsync(me, id, ct);
            else return Results.BadRequest();
            return Results.NoContent();
        });

        // The browser is connected to the meeting (room or voice): the invitation is dealt with. Only ever the caller's own.
        g.MapPost("/meetings/{id:guid}/entered", async (Guid id, HttpContext http, IPopDbContext db, MeetingRingSignal signal, CancellationToken ct) =>
        {
            if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
            await signal.EnteredAsync(me, id, ct);
            return Results.NoContent();
        });
        return g;
    }

    private static async Task<IResult> InviteAsync(Guid id, InviteRequest req, HttpContext http, IPopDbContext db, MeetingInvites invites,
        INotificationGatewayService? notifs, IRealtime realtime, CancellationToken ct)
    {
        if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
        if (req.UserIds is not { Count: > 0 and <= MeetingInvites.MaxPeople })
            return Results.Json(new { code = "invalid_people", message = $"Choose 1 to {MeetingInvites.MaxPeople} people." }, statusCode: 400);
        var r = await invites.InviteAsync(me, id, req.UserIds, ct);
        switch (r.Error)
        {
            case "not_found": return Results.NotFound();
            case "room_locked": return Results.Json(new { code = r.Error, message = "The room is locked. Only the organizer can invite people." }, statusCode: 409);
            case "ended": return Results.Json(new { code = r.Error, message = "This meeting has ended." }, statusCode: 409);
            case "cancelled": return Results.Json(new { code = r.Error, message = "This meeting was cancelled." }, statusCode: 409);
        }
        // The ring first: the open tab then shows the card instead of the notification's banner.
        var ringable = r.Results.Where(x => x.Result is MeetingInviteOutcome.Invited or MeetingInviteOutcome.AlreadyInvited).Select(x => x.UserId).ToList();
        var rang = req.Ring ? await MeetingRingSignal.RingAsync(http, id, me, ringable, ct) : [];
        if (r.Invited.Count > 0)
        {
            var m = await db.Meetings.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.Title, x.StartAt, x.Location, x.RoomPassword }).FirstAsync(ct);
            var name = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).FirstAsync(ct);
            var log = MeetingEndpoints.NotifyLog(http);
            await MeetingEndpoints.PublishBestEffortAsync(notifs, log, "meeting.invited", $"Meeting invite: {m.Title}",
                MeetingEndpoints.InviteMessage(name, m.Title, m.StartAt, m.Location, m.RoomPassword), r.Invited, "normal", HallBooking.DetailUrl(id), me);
            await CalendarDelegateEndpoints.ForwardInvitesAsync(db, notifs, log, id, r.Invited, m.Title, m.StartAt, name, null, ct);
            await MeetingEndpoints.NotifyMeetingChangedAsync(db, realtime, id, [], ct);
        }
        return Results.Ok(new MeetingInviteResponse(r.Results.Select(x => x with { Rang = rang.Contains(x.UserId) }).ToList()));
    }

    private static IResult Refused(string error) => error switch
    {
        "not_found" => Results.NotFound(),
        "password_required" => Results.Json(new { code = error, message = "You're not invited to this meeting. Use its Meeting ID and passcode." }, statusCode: 403),
        _ => Results.Json(new { code = error, message = MeetingRemovals.Message }, statusCode: 403),
    };
}
