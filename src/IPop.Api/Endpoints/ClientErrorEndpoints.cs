using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace IPop.Api.Endpoints;

/// POST /api/diagnostics/client-error: the browser reports an "An unhandled error has occurred" (js/client-error.js),
/// so a broken page or a bad deploy shows up in the API log instead of only on someone's screen. Anonymous (the page
/// may be broken before or after sign-in), 8 KB max, rate limited per client address, and scrubbed: tokens, long
/// digit runs (NIK), e-mail addresses and query strings never reach the log. Nothing is stored in the database.
public static partial class ClientErrorEndpoints
{
    public const string RateLimitPolicy = "client-error";
    private const int MaxBody = 8 * 1024;

    public sealed record Report(string? Kind, string? Message, string? Stack, string? Path, string? Version);

    public static void AddRateLimit(RateLimiterOptions o, int perMinute = 30)
    {
        o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        o.AddPolicy(RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
            IPop.Api.Notifier.ClientAddress.Of(http, http.RequestServices.GetRequiredService<IConfiguration>()) ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));
    }

    public static IEndpointRouteBuilder MapClientErrors(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/diagnostics/client-error", async (HttpContext http, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (http.Request.ContentLength is > MaxBody) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var buffer = new byte[MaxBody + 1];
            var read = 0;
            while (read < buffer.Length && await http.Request.Body.ReadAsync(buffer.AsMemory(read), ct) is var n and > 0) read += n;
            if (read > MaxBody) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

            Report? r;
            try { r = JsonSerializer.Deserialize<Report>(buffer.AsSpan(0, read), new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
            catch (JsonException) { return Results.BadRequest(); }
            if (r is null) return Results.BadRequest();

            logs.CreateLogger("IPop.ClientErrors").LogWarning(
                "Client error {Kind} on {Path} (version {Version}): {Message} | stack: {Stack}",
                Clean(r.Kind, 20), Clean(PathOnly(r.Path), 200), Clean(r.Version, 64), Clean(r.Message, 500), Clean(r.Stack, 2000));
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);
        return app;
    }

    private static string? PathOnly(string? path) => path?.Split('?', '#')[0];

    internal static string Clean(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length > max * 2) s = s[..(max * 2)];
        s = Jwt().Replace(s, "[token]");
        s = Email().Replace(s, "[email]");
        s = Digits().Replace(s, "[n]");
        s = Query().Replace(s, "?[q]");
        // One log entry, always: CR/LF (stack lines included) become " | ", so an anonymous report cannot start a
        // forged "fail: ..." line in the text console log; other control characters become spaces.
        s = NewLine().Replace(s, " | ");
        s = new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return s.Length > max ? s[..max] : s;
    }

    [GeneratedRegex(@"eyJ[\w-]+\.[\w-]+\.[\w-]*")] private static partial Regex Jwt();
    [GeneratedRegex(@"[\w.+-]+@[\w-]+(\.[\w-]+)+")] private static partial Regex Email();
    [GeneratedRegex(@"\r\n|\r|\n|\u2028|\u2029")] private static partial Regex NewLine();
    [GeneratedRegex(@"\d{6,}")] private static partial Regex Digits();
    [GeneratedRegex(@"\?[^\s""')]+")] private static partial Regex Query();
}
