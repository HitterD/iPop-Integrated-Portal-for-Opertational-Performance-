using System.Text.RegularExpressions;
using IPop.Application.News;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

public record NotifierApprovalDecision(string? Decision);

/// Approve / Reject straight from the Notifier popup (BIGIS 71 v5):
///   GET  /api/notifier/approvals/{notificationId}          — { canDecide }: the popup shows the buttons only when true
///   POST /api/notifier/approvals/{notificationId}/decision — { decision: "approve" | "reject" }
/// Only approvals iPop itself can decide: an approval.* notification delivered to me that points at a News post still
/// waiting for approval (/news/{id}). The decision goes through INewsService.ApproveAsync / RejectAsync — the same
/// authorization as Approve / Reject on the News page (Admin, news.publish or news.approve). Every other approval
/// (iDesk e-Form…) answers canDecide = false and is decided in its own system ("Open to approve").
public static partial class NotifierApprovalEndpoints
{
    /// Reject in the popup is a confirmation only (owner decision); News requires a reason, so this one is recorded.
    public const string RejectReason = "Rejected from iPop Notifier.";

    [GeneratedRegex("^/news/([0-9a-fA-F-]{36})(?:[/?#].*)?$")]
    private static partial Regex NewsTarget();

    public static IEndpointRouteBuilder MapNotifierApprovals(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/notifier/approvals").RequireAuthorization();

        g.MapGet("/{notificationId:guid}", async (Guid notificationId, HttpContext http, IPopDbContext db, INewsService news, CancellationToken ct) =>
        {
            var me = IPop.Api.Auth.CurrentUser.IdFromToken(http.User);
            if (me is null) return Results.Unauthorized();
            var newsId = await DecidableNewsAsync(db, news, me.Value, notificationId, ct);
            return Results.Ok(new { canDecide = newsId is not null, kind = newsId is null ? null : "news" });
        });

        g.MapPost("/{notificationId:guid}/decision", async (Guid notificationId, NotifierApprovalDecision req, HttpContext http,
            IPopDbContext db, INewsService news, CancellationToken ct) =>
        {
            var me = IPop.Api.Auth.CurrentUser.IdFromToken(http.User);
            if (me is null) return Results.Unauthorized();
            var approve = string.Equals(req.Decision, "approve", StringComparison.OrdinalIgnoreCase);
            if (!approve && !string.Equals(req.Decision, "reject", StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { code = "invalid", message = "Choose approve or reject." }, statusCode: 400);
            var newsId = await DecidableNewsAsync(db, news, me.Value, notificationId, ct);
            if (newsId is null)
                return Results.Json(new { code = "not_decidable", message = "Open it to approve or reject." }, statusCode: 409);
            var r = approve ? await news.ApproveAsync(me.Value, newsId.Value, ct) : await news.RejectAsync(me.Value, newsId.Value, RejectReason, ct);
            if (!r.Success)
            {
                var sc = r.Error == "not_found" ? 404 : r.Error == "forbidden" ? 403 : 409;
                return Results.Json(new { code = r.Error, message = r.Error == "invalid_transition" ? "Someone already decided this one." : r.Error }, statusCode: sc);
            }
            return Results.Ok(new { decision = approve ? "approved" : "rejected" });
        });
        return app;
    }

    /// The News post id when this notification is mine, an approval, points at a pending post and I may decide it.
    public static async Task<Guid?> DecidableNewsAsync(IPopDbContext db, INewsService news, Guid me, Guid notificationId, CancellationToken ct)
    {
        var req = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.UserId == me && d.RequestId == notificationId)
            .Select(d => new { d.Request.EventType, d.Request.TargetUrl })
            .FirstOrDefaultAsync(ct);
        if (req is null || !req.EventType.Trim().StartsWith("approval.", StringComparison.OrdinalIgnoreCase)) return null;
        var m = NewsTarget().Match(req.TargetUrl ?? "");
        if (!m.Success || !Guid.TryParse(m.Groups[1].Value, out var newsId)) return null;
        var pending = await db.NewsPosts.AsNoTracking().AnyAsync(p => p.Id == newsId && p.Status == "pending", ct);
        return pending && await news.CanManageAsync(me, ct) ? newsId : null;
    }
}
