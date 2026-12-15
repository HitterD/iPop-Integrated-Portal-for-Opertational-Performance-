using System.Threading.RateLimiting;

namespace IPop.Api.Endpoints;

/// <summary>
/// Per-user cap on NAS credential checks (PUT /api/files/credential and /credential/all), BIGIS #55 C.
/// Each check is a real DSM sign-in, and DSM Auto Block counts failures per client IP: all iPop users
/// share the node IP, so one user retrying a wrong password must not get the whole of iPop blocked.
/// </summary>
public static class FileCredentialLimits
{
    public const string Policy = "files-credential";
    public const int PermitLimit = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    public static RateLimitPartition<string> Partition(HttpContext http) => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = PermitLimit, Window = Window, QueueLimit = 0 });
}
