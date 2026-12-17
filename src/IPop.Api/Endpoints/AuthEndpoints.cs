using IPop.Application.Auth;

namespace IPop.Api.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuth(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth");

        g.MapPost("/login", async (LoginRequest req, IAuthWorkflow wf, IPop.Infrastructure.Auth.LoginThrottle throttle,
            HttpContext http, CancellationToken ct) =>
        {
            var ip = Ip(http);
            if (throttle.IsBlocked(ip))
                return Results.Json(new AuthError("throttled", "Too many failed sign-ins from this computer. Try again in 15 minutes."), statusCode: 429);
            var (ok, err, status) = await wf.LoginAsync(req, ip, ct);
            if (status == 200) throttle.RecordSuccess(ip);
            else if (status is 401 or 423) throttle.RecordFailure(ip);
            return status == 200 ? Results.Ok(ok) : Results.Json(err, statusCode: status);
        });

        // Authenticated: the NIK comes from the token, so a caller can only change their own password.
        g.MapPost("/change-password", async (ChangePasswordRequest req, IAuthWorkflow wf, HttpContext http, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            if (nik is null) return Results.Unauthorized();
            var (err, status) = await wf.ChangePasswordAsync(nik, req, Ip(http), ct);
            return status == 200 ? Results.Ok() : Results.Json(err, statusCode: status);
        }).RequireAuthorization();

        g.MapPost("/refresh", async (RefreshRequest req, IAuthWorkflow wf, HttpContext http, CancellationToken ct) =>
        {
            var (ok, err, status) = await wf.RefreshAsync(req, Ip(http), ct);
            return status == 200 ? Results.Ok(ok) : Results.Json(err, statusCode: status);
        });

        // Anonymous; always 202 so the response never reveals whether an account exists.
        // The link points at App:PublicWebUrl (else the allowed web origin that asked), see ResetUrlBase.
        g.MapPost("/forgot-password", async (ForgotPasswordRequest req, IPasswordReset svc,
            IConfiguration cfg, HttpContext http, CancellationToken ct) =>
        {
            await svc.RequestAsync(req, ResetUrlBase(http, cfg), Ip(http), ct);
            return Results.Accepted();
        }).RequireRateLimiting("auth-reset");

        g.MapPost("/reset-password", async (ResetPasswordRequest req, IPasswordReset svc, HttpContext http, CancellationToken ct) =>
        {
            var (err, status) = await svc.ResetAsync(req, Ip(http), ct);
            return status == 200 ? Results.Ok() : Results.Json(err, statusCode: status);
        }).RequireRateLimiting("auth-reset");

        g.MapPost("/logout", async (LogoutRequest req, IAuthWorkflow wf, CancellationToken ct) =>
        {
            await wf.LogoutAsync(req, ct);
            return Results.Ok();
        });

        return app;
    }

    /// The browser's address for audit rows and throttling: behind NPM the raw peer is the proxy for the whole office.
    internal static string? ClientIp(HttpContext http, IConfiguration cfg) => IPop.Api.Notifier.ClientAddress.Of(http, cfg);
    private static string? Ip(HttpContext http) => ClientIp(http, http.RequestServices.GetRequiredService<IConfiguration>());

    /// The public address when one is configured: a link built from the LAN origin (http://192.168.2.89) opens
    /// nowhere outside the office (a phone on mobile data, a home PC). Without it, the allowed origin that asked.
    internal static string ResetUrlBase(HttpContext http, IConfiguration cfg)
    {
        var allowed = cfg.GetSection("Cors:WebOrigins").Get<string[]>() ?? [];
        var origin = http.Request.Headers.Origin.ToString();
        var web = cfg["App:PublicWebUrl"] is { Length: > 0 } publicWeb ? publicWeb
            : allowed.Contains(origin, StringComparer.OrdinalIgnoreCase) ? origin
            : allowed.FirstOrDefault() ?? "http://localhost:5103";
        return web.TrimEnd('/') + "/reset-password";
    }
}
