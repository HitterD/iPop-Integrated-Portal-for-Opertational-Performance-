using IPop.Api.Rbac;
using IPop.Core.Entities;
using IPop.Application.Mail;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Subject tags ([KPI], [SIGN]…). Readers see the official tags plus their own; each person manages only their own;
/// official tags are managed by Admin (the AdminOnly policy checks the role on the server for every call).
public static class MailTagEndpoints
{
    public const string RateLimitPolicy = "mail-tags";

    public record TagRequest(string? Name, string? Color);
    public record OfficialTagRequest(string? Name, string? Description, string? Color, int? SortOrder, bool? IsActive);

    public static IEndpointRouteBuilder MapMailTags(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/mail/tags").RequireAuthorization().RequirePermission("mail.read");

        // GET /api/mail/tags — official (active) + my tags, with unread Inbox counts per tag.
        g.MapGet("", async (HttpContext http, IPopDbContext db, MailTagManager svc, CancellationToken ct) =>
            await UserId(http, db) is { } uid ? Results.Ok(await svc.ListAsync(uid, ct)) : Results.Unauthorized());

        g.MapPost("", async (TagRequest req, HttpContext http, IPopDbContext db, MailTagManager svc, CancellationToken ct) =>
            await UserId(http, db) is { } uid ? Result(await svc.CreateMineAsync(uid, req.Name, req.Color, ct)) : Results.Unauthorized())
            .RequireRateLimiting(RateLimitPolicy);

        g.MapPut("/{id:guid}", async (Guid id, TagRequest req, HttpContext http, IPopDbContext db, MailTagManager svc, CancellationToken ct) =>
            await UserId(http, db) is { } uid ? Result(await svc.UpdateMineAsync(uid, id, req.Name, req.Color, ct)) : Results.Unauthorized())
            .RequireRateLimiting(RateLimitPolicy);

        g.MapDelete("/{id:guid}", async (Guid id, HttpContext http, IPopDbContext db, MailTagManager svc, CancellationToken ct) =>
            await UserId(http, db) is not { } uid ? Results.Unauthorized()
            : await svc.DeleteMineAsync(uid, id, ct) ? Results.Ok(new { success = true })
            : Results.Json(new { code = "not_found", message = "Tag not found." }, statusCode: 404))
            .RequireRateLimiting(RateLimitPolicy);

        var admin = app.MapGroup("/api/admin/mail/tags").RequireAuthorization("AdminOnly");

        admin.MapGet("", async (MailTagManager svc, CancellationToken ct) => Results.Ok(await svc.ListOfficialAsync(ct)));

        admin.MapPost("", async (OfficialTagRequest req, HttpContext http, IPopDbContext db, MailTagManager svc, CancellationToken ct) =>
            await AuditedAsync(http, db, "admin.mail-tag.create", await svc.CreateOfficialAsync(req.Name, req.Description, req.Color, ct), ct)).RequireRateLimiting(RateLimitPolicy);

        admin.MapPut("/{id:guid}", async (Guid id, OfficialTagRequest req, HttpContext http, IPopDbContext db, MailTagManager svc, CancellationToken ct) =>
            await AuditedAsync(http, db, "admin.mail-tag.update", await svc.UpdateOfficialAsync(id, req.Description, req.Color, req.SortOrder, req.IsActive, ct), ct)).RequireRateLimiting(RateLimitPolicy);

        return app;
    }

    private static async Task<Guid?> UserId(HttpContext http, IPopDbContext db)
    {
        if (IPop.Api.Auth.CurrentUser.IdFromToken(http.User) is { } fromToken) return fromToken;
        var nik = http.User.FindFirst("nik")?.Value;
        return string.IsNullOrEmpty(nik) ? null : (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik))?.Id;
    }

    /// Official tags change what everyone sees, so each admin change leaves an audit entry.
    private static async Task<IResult> AuditedAsync(HttpContext http, IPopDbContext db, string action, MailTagResult r, CancellationToken ct)
    {
        if (r.Ok && r.Tag is not null)
        {
            db.AuditLogs.Add(new AuditLog
            {
                ActorNik = http.User.FindFirst("nik")?.Value, Action = action, Entity = "MailTag", EntityId = r.Tag.Id.ToString(),
                IpAddress = http.Connection.RemoteIpAddress?.ToString(), CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }
        return Result(r);
    }

    /// replacedPersonal rides along on an official create that switched off people's own tags of the same name.
    private static IResult Result(MailTagResult r)
        => r.Ok && r.Replaced > 0 && r.Tag is { } t
            ? Results.Ok(new { t.Id, t.Name, t.Color, t.Description, t.IsOfficial, t.SortOrder, t.IsActive, replacedPersonal = r.Replaced })
        : r.Ok ? Results.Ok(r.Tag)
        : Results.Json(new { code = r.Code, message = r.Message }, statusCode: r.Code == "not_found" ? 404 : 422);
}
