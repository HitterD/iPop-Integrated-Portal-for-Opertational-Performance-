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

    /// <summary>1-minute segments: a sliding window, so 5 per 10 minutes is a real cap. A fixed window let one user
    /// send 5 just before a boundary and 5 just after (10 refusals to one NAS within seconds).</summary>
    public const int SegmentsPerWindow = 10;

    public static RateLimitPartition<string> Partition(HttpContext http) => RateLimitPartition.GetSlidingWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => Options());

    /// <summary>The limiter settings; tests pass a short window to check the sliding behaviour in real time.</summary>
    public static SlidingWindowRateLimiterOptions Options(TimeSpan? window = null) => new()
    {
        PermitLimit = PermitLimit, Window = window ?? Window, SegmentsPerWindow = SegmentsPerWindow, QueueLimit = 0,
        AutoReplenishment = true,
    };
}
