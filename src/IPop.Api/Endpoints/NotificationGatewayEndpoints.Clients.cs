using System.Security.Cryptography;
using System.Threading.RateLimiting;
using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Outside clients of the gateway: who may knock how often, and the admin's way to stop one or give it a new secret.
public static partial class NotificationGatewayEndpoints
{
    public const string ClientRateLimitPolicy = "gateway-client";

    /// Publish and retry, per address, before the secret is looked at (each check costs an Argon2 hash of 64 MB).
    /// Wide enough for a system that sends one notification per employee in a loop.
    public static void AddClientRateLimit(RateLimiterOptions o, int perMinute = 600) =>
        o.AddPolicy(ClientRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(AddressOf(http),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));

    /// Wrong secrets: 10 a minute per address and client id, so one misconfigured app never blocks another on the same server.
    private static readonly PartitionedRateLimiter<string> WrongSecrets = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));

    private static string AddressOf(HttpContext http) =>
        IPop.Api.Notifier.ClientAddress.Of(http, http.RequestServices.GetRequiredService<IConfiguration>()) ?? "unknown";

    /// The client behind X-Client-Id / X-Client-Secret, or the answer to send instead (401, or 429 after too many wrong secrets).
    private static async Task<(NotificationGatewayClientInfo? Client, IResult? Refused)> SignInClientAsync(
        HttpContext http, INotificationGatewayService svc, CancellationToken ct)
    {
        var key = AddressOf(http) + "|" + http.Request.Headers["X-Client-Id"].FirstOrDefault();
        using (var left = WrongSecrets.AttemptAcquire(key, 0))
            if (!left.IsAcquired) return (null, RateLimited());
        if (await AuthenticateRetryClientAsync(http, svc, ct) is { } client) return (client, null);
        WrongSecrets.AttemptAcquire(key).Dispose();
        return (null, Results.Unauthorized());
    }

    private static IResult RateLimited() =>
        Results.Json(new { code = NotificationErrors.RateLimited, message = "Rate limit exceeded." }, statusCode: 429);

    private static IResult ModuleEventType(string eventType) =>
        Results.Json(new { code = NotificationErrors.EventTypeNotAllowed, message = $"Event type \"{eventType}\" belongs to an iPop module." }, statusCode: 422);

    internal static void MapClientAdmin(RouteGroupBuilder v1)
    {
        // Off = every call with its secret is refused from now on. Notifications already sent stay.
        v1.MapPut("/clients/{id:guid}/active", async (Guid id, ClientActiveRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var (client, refused) = await OutsideClientAsync(db, id, ct);
            if (client is null) return refused!;
            client.IsActive = req.IsActive;
            AdminEndpoints.Audit(db, AdminEndpoints.CallerNik(http), req.IsActive ? "admin.gateway.activate" : "admin.gateway.deactivate",
                client.ClientId, DateTime.UtcNow, "NotificationGatewayClient");
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // A new random secret; the old one stops working at once. The answer is the only time it is readable.
        v1.MapPost("/clients/{id:guid}/secret", async (Guid id, HttpContext http, IPopDbContext db, IPasswordHasher hasher, CancellationToken ct) =>
        {
            var (client, refused) = await OutsideClientAsync(db, id, ct);
            if (client is null) return refused!;
            var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            client.SecretHash = hasher.Hash(secret);
            client.SecretRotatedAt = DateTime.UtcNow;
            AdminEndpoints.Audit(db, AdminEndpoints.CallerNik(http), "admin.gateway.secret", client.ClientId, client.SecretRotatedAt.Value, "NotificationGatewayClient");
            await db.SaveChangesAsync(ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { secret });
        }).RequireAuthorization("AdminOnly");
    }

    /// iPop's own module rows are refused: switching one off would silence that module for everyone.
    private static async Task<(NotificationGatewayClient? Client, IResult? Refused)> OutsideClientAsync(IPopDbContext db, Guid id, CancellationToken ct)
    {
        var client = await db.NotificationGatewayClients.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (client is null) return (null, Results.NotFound());
        return client.SecretHash == GatewayModules.InternalSecret
            ? (null, Results.Conflict(new { code = "internal_client", message = "This client belongs to an iPop module and can't be changed." }))
            : (client, null);
    }

    public record ClientActiveRequest(bool IsActive);
}
