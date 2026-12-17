using IPop.Api.Rbac;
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

        admin.MapPost("", async (OfficialTagRequest req, MailTagManager svc, CancellationToken ct) =>
            Result(await svc.CreateOfficialAsync(req.Name, req.Description, req.Color, ct))).RequireRateLimiting(RateLimitPolicy);

        admin.MapPut("/{id:guid}", async (Guid id, OfficialTagRequest req, MailTagManager svc, CancellationToken ct) =>
            Result(await svc.UpdateOfficialAsync(id, req.Description, req.Color, req.SortOrder, req.IsActive, ct))).RequireRateLimiting(RateLimitPolicy);

        return app;
    }

    private static async Task<Guid?> UserId(HttpContext http, IPopDbContext db)
    {
        if (IPop.Api.Auth.CurrentUser.IdFromToken(http.User) is { } fromToken) return fromToken;
        var nik = http.User.FindFirst("nik")?.Value;
        return string.IsNullOrEmpty(nik) ? null : (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik))?.Id;
    }

    private static IResult Result(MailTagResult r)
        => r.Ok ? Results.Ok(r.Tag)
        : Results.Json(new { code = r.Code, message = r.Message }, statusCode: r.Code == "not_found" ? 404 : 422);
}
