using System.Text;
using System.Text.Json;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Tickets;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// iDesk → iPop: "is this person's iPop Notifier running?" (BIGIS 71). iDesk holds back its own Web Push for a person
/// while the Notifier shows the iDesk toast, so nothing arrives twice. Same trust as <c>/api/idesk/webhook</c>:
/// anonymous but signed with the existing iDesk↔iPop HMAC scheme (<see cref="IdeskSignature"/>: client id header,
/// timestamp within ±5 min, lowercase hex HMAC-SHA256(secret, "{timestamp}.{rawBody}")), so no new credential exists.
///   POST /api/idesk/notifier-presence   body {"email":"person@santos.co.id"}   →   200 {"online":true|false}
/// 401 bad/missing signature or client id · 400 unreadable body · 413 body over 4 KB · 503 integration not configured · 429 over 600 requests/min from one address.
/// An unknown email answers {"online":false} (the endpoint never says whether an address exists).
public static class IdeskPresenceEndpoint
{
    public const string RateLimitPolicy = "idesk-presence"; // 600/min per address (the webhook's policy is 120/min)
    private const int MaxBytes = 4 * 1024;

    public static IEndpointRouteBuilder MapIdeskNotifierPresence(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/idesk/notifier-presence", async (HttpContext http, IdeskOptions options, IPopDbContext db, CancellationToken ct) =>
        {
            var body = await ReadBodyAsync(http.Request, ct);
            var (status, result) = await EvaluateAsync(db, options, http.Request.Headers, body, DateTimeOffset.UtcNow, ct);
            return Results.Json(result, statusCode: status);
        }).AllowAnonymous().DisableAntiforgery().RequireRateLimiting(RateLimitPolicy);
        return app;
    }

    /// Status + JSON for a request; <paramref name="body"/> null = too large. Separate from the route so it is testable.
    public static async Task<(int Status, object Result)> EvaluateAsync(IPopDbContext db, IdeskOptions options, IHeaderDictionary h,
        string? body, DateTimeOffset now, CancellationToken ct)
    {
        if (!options.IsConfigured) return (503, new { code = "not_configured" });
        if (body is null) return (413, new { code = "too_large" });
        if (!string.Equals(h[IdeskSignature.ClientIdHeader].ToString(), options.ClientId, StringComparison.Ordinal)
            || !IdeskSignature.Verify(options.ClientSecret, h[IdeskSignature.TimestampHeader], h[IdeskSignature.SignatureHeader], body, now))
            return (401, new { code = "unauthorized" });

        string? email;
        try
        {
            using var doc = JsonDocument.Parse(body);
            email = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        catch (JsonException) { email = null; }
        email = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(email) || email.Length > 320) return (400, new { code = "invalid" });

        var since = now.UtcDateTime - NotifierDevice.OnlineWindow;
        var online = await db.NotifierDevices.AsNoTracking()
            .AnyAsync(d => d.LastSeenAt >= since && d.User.IsActive && d.User.Email.ToLower() == email, ct);
        return (200, new { online });
    }

    private static async Task<string?> ReadBodyAsync(HttpRequest req, CancellationToken ct)
    {
        if (req.ContentLength > MaxBytes) return null;
        using var ms = new MemoryStream();
        var buffer = new byte[1024];
        int n;
        while ((n = await req.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > MaxBytes) return null;
            ms.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}
