using IPop.Core.Entities;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;

namespace IPop.Api.Endpoints;

/// <summary>Admin-only, manually triggered NAS maintenance (BIGIS #55).</summary>
public static class FileAdminEndpoints
{
    /// <summary>The caller must send this phrase: the reset is only safe once ICT confirmed the SPJ Allow List.</summary>
    public const string ResetConfirmation = "spj-allow-list-confirmed";

    public static IEndpointRouteBuilder MapFileAdmin(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/files").RequireAuthorization("AdminOnly");

        // One-time: clear "password no longer accepted" on SPJ rows that the IP block marked invalid.
        g.MapPost("/reset-spj-credentials", async (ResetRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (req.Confirm != ResetConfirmation)
                return Results.BadRequest(new { code = "confirmation_required", message = $"Send confirm = \"{ResetConfirmation}\" once the iPop node IPs are on the SPJ Allow List." });
            var count = await SynologyCredentialRepair.ResetSpjAsync(db, ct);
            db.AuditLogs.Add(new AuditLog
            {
                ActorNik = http.User.FindFirst("nik")?.Value, Action = "files.reset_spj_credentials", Entity = "SynologyCredential",
                EntityId = $"spj:{count}", IpAddress = http.Connection.RemoteIpAddress?.ToString(), CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { server = SynologyCredentialRepair.Server, reset = count });
        });
        return app;
    }

    public record ResetRequest(string? Confirm);
}
