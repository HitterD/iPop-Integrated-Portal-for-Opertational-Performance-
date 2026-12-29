using IPop.Application.MeetingRooms;
using IPop.Application.Realtime;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;

namespace IPop.Api.Endpoints;

/// Meeting links (Meeting rooms 10): open and join a booking by Meeting ID + passcode, and the organizer's room lock.
/// The passcode only ever travels in a POST body: never in a path or query, so no access log, proxy log or Referer has it.
public static class MeetingLinkEndpoints
{
    public record LinkRequest(string? Code, string? Passcode);
    public record LockRequest(bool Locked);

    public const string WrongMessage = "The Meeting ID or passcode isn't right.";

    /// On the /api/meeting-rooms group (signed in + calls.use).
    public static RouteGroupBuilder MapMeetingLinks(this RouteGroupBuilder g)
    {
        // The prep screen: who is inside, the window, the lock.
        g.MapPost("/links/open", async (LinkRequest req, HttpContext http, IPopDbContext db, IMeetingLinkService links, CancellationToken ct) =>
        {
            if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
            var r = await links.OpenAsync(me, req.Code, req.Passcode, ct);
            return r.Error is null ? Results.Ok(r.Link) : Refused(http, r);
        });

        // Join: 200 = the room token; 409 { code = state, link } when the meeting is not open for the viewer (too early,
        // ended, cancelled, locked, old passcode); room errors as POST /{key}/join.
        g.MapPost("/links/join", async (LinkRequest req, HttpContext http, IPopDbContext db, IMeetingLinkService links, CancellationToken ct) =>
        {
            if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
            var (check, join) = await links.JoinAsync(me, req.Code, req.Passcode, ct);
            if (check.Error is not null) return Refused(http, check);
            if (join is null) return Results.Json(new { code = check.Link!.State, message = StateMessage(check.Link.State), link = check.Link }, statusCode: 409);
            await IPop.Api.MeetingRooms.MeetingRingSignal.JoinedAsync(http, me, join, ct);
            return MeetingRoomEndpoints.JoinResponse(join);
        });

        // The invitation to share (Meeting ID, passcode, the booker's times): organizer and invitees only, 404 for anyone else.
        g.MapGet("/meetings/{id:guid}/invitation", async (Guid id, HttpContext http, IPopDbContext db, IMeetingLinkService links, CancellationToken ct) =>
        {
            if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
            http.Response.Headers.CacheControl = "no-store";
            return await links.InvitationAsync(me, id, ct) is { } invitation ? Results.Ok(invitation) : Results.NotFound();
        });

        // Lock room (organizer, while the meeting runs): only invited people can still join; people inside stay.
        g.MapPut("/meetings/{id:guid}/lock", async (Guid id, LockRequest req, HttpContext http, IPopDbContext db, IMeetingLinkService links,
            IRealtime realtime, CancellationToken ct) =>
        {
            if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
            switch (await links.SetLockAsync(me, id, req.Locked, ct))
            {
                case "not_found": return Results.NotFound();
                case "forbidden": return Results.Json(new { code = "forbidden", message = "Only the organizer can lock the room." }, statusCode: 403);
                case "cancelled": return Results.Json(new { code = "cancelled", message = "This meeting was cancelled." }, statusCode: 409);
                case "not_hall_room": return Results.Json(new { code = "not_hall_room", message = "This meeting is not in a meeting room." }, statusCode: 409);
                case "not_running": return Results.Json(new { code = "not_running", message = "You can lock the room only while the meeting is on." }, statusCode: 409);
            }
            await MeetingEndpoints.NotifyMeetingChangedAsync(db, realtime, id, [], ct);
            return Results.Ok(new { locked = req.Locked });
        });
        return g;
    }

    /// 403 wrong (one message for a wrong Meeting ID and a wrong passcode), 403 not_invited (taken off the meeting) or 429 too_many_attempts (+ Retry-After).
    private static IResult Refused(HttpContext http, MeetingLinkResult r)
    {
        if (r.Error == "too_many_attempts")
        {
            http.Response.Headers.RetryAfter = r.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(new { code = r.Error, message = "Too many tries. Try again in a few minutes.", retryAfter = r.RetryAfterSeconds },
                statusCode: 429);
        }
        if (r.Error == MeetingRemovals.Error) return Results.Json(new { code = r.Error, message = MeetingRemovals.Message }, statusCode: 403);
        return Results.Json(new { code = "wrong", message = WrongMessage, triesLeft = r.TriesLeft }, statusCode: 403);
    }

    public static string StateMessage(string state) => state switch
    {
        MeetingLinkState.Early => "This meeting hasn't started. You can join from 10 minutes before the start.",
        MeetingLinkState.Ended => "This meeting has ended.",
        MeetingLinkState.Cancelled => "This meeting was cancelled. The link no longer works.",
        MeetingLinkState.Locked => "The room is locked. Only invited people can join.",
        MeetingLinkState.OldPasscode => "This link no longer works. The passcode was changed.",
        _ => "This meeting is not open.",
    };
}
