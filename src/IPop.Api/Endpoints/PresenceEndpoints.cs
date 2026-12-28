using IPop.Api.Presence;
using IPop.Core.Presence;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

public static class PresenceEndpoints
{
    public static IEndpointRouteBuilder MapPresence(this IEndpointRouteBuilder app)
    {
        // Heartbeat: sent by every open iPop tab (visible or not) every 30s and whenever the
        // computer's idle state flips. Stamps LastSeenAt server-side (never trust the client's
        // clock), records idle, then broadcasts only if the effective status actually changed.
        app.MapPost("/api/presence/beat", async (
            BeatRequest? req, IPopDbContext db, PresenceBroadcaster presence, PresenceDevices devices,
            ICalendarLeaveService leave, HttpContext http, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            if (nik is null) return Results.Unauthorized();

            var now = DateTime.UtcNow;
            // Away only when every open device is idle: one active computer keeps the user on.
            var idle = devices.Beat(nik, req?.Device, req?.Idle == true, now);
            var row = await db.Users.AsNoTracking()
                .Where(u => u.Nik == nik)
                .Select(u => new { u.Id, u.PresenceManualStatus, u.PresenceBusyUntilUtc, u.PresenceLastSeenAt, u.PresenceIsIdle })
                .FirstOrDefaultAsync(ct);
            // The stored status without leave and with a Busy that may have run out: both can have changed while the API was
            // down, and then the change is announced. Must come before the write below.
            if (row is not null)
                presence.Seed(nik, PresenceStatus.ComputeStatus(row.PresenceLastSeenAt, row.PresenceManualStatus, now, row.PresenceIsIdle));
            var manual = PresenceStatus.EffectiveManual(row?.PresenceManualStatus, row?.PresenceBusyUntilUtc, now);
            await db.Users.Where(u => u.Nik == nik)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.PresenceLastSeenAt, now)
                    .SetProperty(u => u.PresenceLastBeatAt, now)
                    .SetProperty(u => u.PresenceIsIdle, idle), ct);

            // Leave is one cached read for everyone (never a query per beat).
            var (onLeave, backOn) = row is null ? (false, null) : (await leave.GetEveryoneOnLeaveAsync(ct)).For(row.Id);
            var status = PresenceStatus.ComputeStatusWithLeave(now, manual, now, idle, onLeave);
            if (presence.Track(nik, status)) await presence.BroadcastAsync(nik, row?.Id, status, ct);
            return Results.Ok(new { status, busyUntil = manual == "busy" ? row?.PresenceBusyUntilUtc : null, backOn });
        }).RequireAuthorization();

        // Sign-out from one device: drop its lease now instead of waiting out the heartbeat. If no
        // other device is still beating, the user is offline immediately (last seen = last beat).
        app.MapPost("/api/presence/leave", async (
            BeatRequest? req, IPopDbContext db, PresenceBroadcaster presence, PresenceDevices devices,
            ICalendarLeaveService leave, HttpContext http, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            if (nik is null) return Results.Unauthorized();

            var now = DateTime.UtcNow;
            var remaining = devices.Leave(nik, req?.Device, now);
            string status;
            if (remaining is { } idle)
            {
                await db.Users.Where(u => u.Nik == nik)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.PresenceIsIdle, idle), ct);
                var row = await db.Users.AsNoTracking().Where(u => u.Nik == nik)
                    .Select(u => new { u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceBusyUntilUtc }).FirstAsync(ct);
                status = PresenceStatus.ComputeStatus(row.PresenceLastSeenAt,
                    PresenceStatus.EffectiveManual(row.PresenceManualStatus, row.PresenceBusyUntilUtc, now), now, idle);
            }
            else
            {
                var cutoff = now - PresenceStatus.OfflineAfter;
                await db.Users.Where(u => u.Nik == nik && u.PresenceLastSeenAt > cutoff)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.PresenceLastSeenAt, cutoff), ct);
                status = "off";
            }
            var userId = await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
            var (onLeave, backOn) = userId is { } id ? (await leave.GetEveryoneOnLeaveAsync(ct)).For(id) : (false, null);
            status = PresenceStatus.ApplyLeave(status, onLeave);
            if (presence.Track(nik, status)) await presence.BroadcastAsync(nik, userId, status, ct);
            return Results.Ok(new { status, backOn });
        }).RequireAuthorization();

        // Manual override: "busy" or null (back to automatic). Anything else is rejected —
        // "on"/"away"/"off" are derived, never set by hand. Busy takes an optional duration
        // ("1h", "2h", "today"; none = until turned off); the end is computed here, never trusted
        // from the client, and the sweep returns the user to automatic once it passes.
        app.MapPost("/api/presence/status", async (
            SetStatusRequest req, IPopDbContext db, PresenceBroadcaster presence,
            ICalendarLeaveService leave, HttpContext http, CancellationToken ct) =>
        {
            if (req.Status is not null and not "busy")
                return Results.BadRequest(new { code = "invalid_status", message = "Status must be \"busy\" or null." });

            var nik = http.User.FindFirst("nik")?.Value;
            if (nik is null) return Results.Unauthorized();

            var now = DateTime.UtcNow;
            var before = await db.Users.AsNoTracking()
                .Where(u => u.Nik == nik)
                .Select(u => new { u.Id, u.PresenceLastSeenAt, u.PresenceIsIdle, u.TimeZoneId })
                .FirstAsync(ct);
            DateTime? until = null;
            if (req.Status == "busy"
                && !PresenceStatus.TryBusyUntil(req.Duration, now, UserTimeZone(before.TimeZoneId), out until))
                return Results.BadRequest(new { code = "invalid_duration", message = "Duration must be 1h, 2h, today or empty." });
            await db.Users.Where(u => u.Nik == nik)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.PresenceManualStatus, req.Status)
                    .SetProperty(u => u.PresenceBusyUntilUtc, until), ct);

            // Busy is still stored while on leave (it applies again the day leave ends); leave shows meanwhile.
            var (onLeave, backOn) = (await leave.GetEveryoneOnLeaveAsync(ct)).For(before.Id);
            var status = PresenceStatus.ComputeStatusWithLeave(before.PresenceLastSeenAt, req.Status, now, before.PresenceIsIdle, onLeave);
            if (presence.Track(nik, status)) await presence.BroadcastAsync(nik, before.Id, status, ct);
            return Results.Ok(new { status, busyUntil = until, backOn });
        }).RequireAuthorization();

        // Several people's presence by user id (ids=guid,guid; at most 200): status incl. "leave" and, only then, backOn
        // ("yyyy-MM-dd", the first working day after the leave run, as on the person page). No NIK or position: keyed by id.
        app.MapGet("/api/presence/people", async (string? ids, IPopDbContext db, ICalendarLeaveService leave, CancellationToken ct) =>
            Results.Ok(await PeopleAsync(db, leave, ParseIds(ids), DateTime.UtcNow, ct))).RequireAuthorization();

        // Item 261: the Web reads Presence:ClientIdOnly here before it connects to /hubs/app, so a rollback is a
        // server setting (no Web rebuild). Same answer for everyone; the hub itself keeps admins in the legacy group.
        app.MapGet("/api/presence/config", (IConfiguration config) =>
            Results.Ok(new { idOnly = IPop.Api.Realtime.PresenceLegacyPolicy.ClientIdOnly(config) })).RequireAuthorization();

        return app;
    }

    public const int MaxPeople = 200;

    internal static IReadOnlyList<Guid> ParseIds(string? ids) =>
        (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Distinct().Take(MaxPeople).ToList();

    /// Active people only, in no particular order; unknown or inactive ids are left out.
    public static async Task<List<PresencePersonDto>> PeopleAsync(IPopDbContext db, ICalendarLeaveService? leave,
        IReadOnlyList<Guid> ids, DateTime now, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var rows = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && u.IsActive)
            .Select(u => new { u.Id, u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceBusyUntilUtc, u.PresenceIsIdle })
            .ToListAsync(ct);
        var everyone = await LeavePresence.EveryoneAsync(leave, ct);
        return rows.Select(u =>
        {
            var (onLeave, backOn) = everyone.For(u.Id);
            var manual = PresenceStatus.EffectiveManual(u.PresenceManualStatus, u.PresenceBusyUntilUtc, now);
            return new PresencePersonDto(u.Id, PresenceStatus.ComputeStatusWithLeave(u.PresenceLastSeenAt, manual, now, u.PresenceIsIdle, onLeave), backOn);
        }).ToList();
    }

    /// Status = "on" | "away" | "busy" | "off" | "leave"; BackOn only with "leave".
    public record PresencePersonDto(Guid UserId, string Status, DateOnly? BackOn);

    internal static TimeZoneInfo UserTimeZone(string? id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id ?? "SE Asia Standard Time"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
    }

    public record SetStatusRequest(string? Status, string? Duration = null);
    /// Device = a random id per open tab, so idle is tracked per device.
    public record BeatRequest(bool Idle, string? Device = null);
}
