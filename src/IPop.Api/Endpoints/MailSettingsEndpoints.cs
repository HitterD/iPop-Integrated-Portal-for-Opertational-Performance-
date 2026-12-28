using IPop.Api.Rbac;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// What the Mail settings panel needs beyond the existing label/rule/template/auto-reply endpoints.
public static class MailSettingsEndpoints
{
    public static IEndpointRouteBuilder MapMailSettings(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/mail").RequireAuthorization().RequirePermission("mail.read");

        // GET /api/mail/rule-preview?senderContains=hr@ — how many of my latest 200 received messages a rule would label.
        g.MapGet("/rule-preview", async (string? senderContains, HttpContext http, IPopDbContext db, CancellationToken ct) =>
            await UserId(http, db) is { } uid ? Results.Ok(await MailRulePreview.RunAsync(db, uid, senderContains, ct)) : Results.Unauthorized());

        return app;
    }

    private static async Task<Guid?> UserId(HttpContext http, IPopDbContext db)
    {
        if (IPop.Api.Auth.CurrentUser.IdFromToken(http.User) is { } fromToken) return fromToken;
        var nik = http.User.FindFirst("nik")?.Value;
        return string.IsNullOrEmpty(nik) ? null : (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik))?.Id;
    }
}
