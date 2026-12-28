using IPop.Application.Auth;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Admin > Sessions: who is signed in where, and signing them out. The caller's own sign-in is known from the
/// access token's session family, so no refresh token has to travel (in a URL every proxy would log it).
public static class AdminSessionEndpoints
{
    internal static void MapAdminSessions(this RouteGroupBuilder g)
    {
        g.MapGet("/sessions", async (IPopDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var own = OwnFamily(http);
            var items = await db.AuthSessions.AsNoTracking()
                .Where(s => s.RevokedAt == null && s.ExpiresAt > now)
                .OrderByDescending(s => s.CreatedAt).Take(200)
                .Select(s => new AdminSessionRow(s.Id, s.User.Nik, s.User.Name,
                    s.DeviceFingerprint, s.IpAddress, s.CreatedAt, s.ExpiresAt,
                    own != null && s.FamilyId == own))
                .ToListAsync(ct);
            return Results.Ok(items);
        });

        // One person's live sessions, for the user inspector (the global list caps at 200).
        g.MapGet("/{nik}/sessions", async (string nik, IPopDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var own = OwnFamily(http);
            var items = await db.AuthSessions.AsNoTracking()
                .Where(s => s.User.Nik == nik && s.RevokedAt == null && s.ExpiresAt > now)
                .OrderByDescending(s => s.CreatedAt).Take(50)
                .Select(s => new AdminSessionRow(s.Id, s.User.Nik, s.User.Name,
                    s.DeviceFingerprint, s.IpAddress, s.CreatedAt, s.ExpiresAt,
                    own != null && s.FamilyId == own))
                .ToListAsync(ct);
            return Results.Ok(items);
        });

        g.MapPost("/sessions/revoke-others", async (RevokeOthersRequest? req, ITokenService tokens,
            IPopDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var own = OwnFamily(http);
            var currentHash = CurrentHash(req, tokens);
            // The caller's own sign-in always survives; when it cannot be recognised, nobody is signed out.
            if (own is null && req?.CurrentSessionId is null && currentHash is null)
                return Results.BadRequest(new { code = "current_session_unknown", message = "Sign in again, then retry." });

            var query = db.AuthSessions.Where(s => s.RevokedAt == null && s.ExpiresAt > now
                && (own == null || s.FamilyId == null || s.FamilyId != own));
            if (req?.CurrentSessionId is { } id)
                query = query.Where(s => s.Id != id);
            else if (currentHash is not null)
                query = query.Where(s => s.RefreshTokenHash != currentHash);

            var count = await query.ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
            AdminEndpoints.Audit(db, AdminEndpoints.CallerNik(http), "admin.session.revoke-others", "revoked=" + count, now);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { count });
        });

        // Headless browsers (screenshots, test runs) pile up sessions; sign them out in one go.
        // Same "Headless" marker AdminHumanize.ParseDevice uses to label a session Automated.
        g.MapPost("/sessions/revoke-automated", async (RevokeOthersRequest? req, ITokenService tokens,
            IPopDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var own = OwnFamily(http);
            var currentHash = CurrentHash(req, tokens);
            var count = await db.AuthSessions
                .Where(s => s.RevokedAt == null && s.ExpiresAt > now
                    && s.DeviceFingerprint != null && s.DeviceFingerprint.Contains("Headless")
                    && (own == null || s.FamilyId == null || s.FamilyId != own)
                    && (currentHash == null || s.RefreshTokenHash != currentHash))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
            AdminEndpoints.Audit(db, AdminEndpoints.CallerNik(http), "admin.session.revoke-automated", "revoked=" + count, now);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { count });
        });

        g.MapPost("/sessions/{id:guid}/revoke", async (Guid id, IPopDbContext db,
            HttpContext http, CancellationToken ct) =>
        {
            var changed = await db.AuthSessions
                .Where(s => s.Id == id && s.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTime.UtcNow), ct);
            if (changed == 0) return Results.NotFound();
            AdminEndpoints.Audit(db, AdminEndpoints.CallerNik(http), "admin.session.revoke", id.ToString(), DateTime.UtcNow);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });

        g.MapPost("/{nik}/sessions/revoke-all", async (string nik, IPopDbContext db,
            HttpContext http, CancellationToken ct) =>
        {
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik, ct);
            if (user is null) return Results.NotFound();
            await AdminEndpoints.RevokeSessions(db, user.Id, DateTime.UtcNow, ct);
            AdminEndpoints.Audit(db, AdminEndpoints.CallerNik(http), "admin.session.revoke-all", nik, DateTime.UtcNow);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });
    }

    private static Guid? OwnFamily(HttpContext http) =>
        Guid.TryParse(http.User.FindFirst(AccessTokenGuard.SessionClaim)?.Value, out var family) ? family : null;

    /// Tabs opened before item 396 still post their refresh token. Remove with RevokeOthersRequest one release later.
    private static string? CurrentHash(RevokeOthersRequest? req, ITokenService tokens) =>
        string.IsNullOrWhiteSpace(req?.CurrentRefreshToken) ? null : tokens.HashRefreshToken(req.CurrentRefreshToken);

    public record AdminSessionRow(Guid Id, string Nik, string Name, string? DeviceFingerprint,
        string? IpAddress, DateTime CreatedAt, DateTime ExpiresAt, bool IsCurrent = false);
    public record RevokeOthersRequest(string? CurrentRefreshToken = null, Guid? CurrentSessionId = null);
}
