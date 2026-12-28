using System.Security.Cryptography;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Calendar feed (ICS · LAN only, #110): a tokenised read-only URL of my own iPop calendar for Outlook Classic or
/// MDaemon WorldClient inside the office network. "LAN only" comes from ipop.santos.co.id resolving only in internal DNS;
/// the server does not check client addresses, so the secret token is the credential (rate limited per client address). The raw token (256-bit CSPRNG) is returned once, on create/regenerate;
/// the database keeps only its SHA-256. Private events and imported/mirrored events are never in the feed.
public static class CalendarIcsEndpoints
{
    public const string FeedPath = "/api/calendar/ics/";
    public const string RateLimitPolicy = "calendar-ics";

    public record IcsStatusDto(bool Exists, bool IncludeDetails, DateTime? LastFetchedAt, DateTime? CreatedAt, string? MaskedUrl);
    public record IcsCreatedDto(string Url, bool IncludeDetails, string MaskedUrl);
    public record IcsPatchRequest(bool IncludeDetails);

    public static IEndpointRouteBuilder MapCalendarIcs(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/calendar/external/ics").RequireAuthorization();

        g.MapGet("", async (HttpContext http, IPopDbContext db, ExternalCalendarOptions options, CancellationToken ct) =>
        {
            if (ExternalCalendarEndpoints.Me(http) is not { } me) return Results.Unauthorized();
            var feed = await ActiveAsync(db, me, ct);
            return Results.Ok(feed is null
                ? new IcsStatusDto(false, false, null, null, null)
                : new IcsStatusDto(true, feed.IncludeDetails, feed.LastFetchedAt, feed.CreatedAt, Masked(options, feed.TokenHash)));
        });

        g.MapPost("", async (HttpContext http, IPopDbContext db, ExternalCalendarOptions options, CancellationToken ct) =>
        {
            if (ExternalCalendarEndpoints.Me(http) is not { } me) return Results.Unauthorized();
            var (raw, feed) = await CreateAsync(db, me, ct);
            return Results.Ok(new IcsCreatedDto(UrlFor(options, raw), feed.IncludeDetails, Masked(options, feed.TokenHash)));
        });

        g.MapPatch("", async (IcsPatchRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (ExternalCalendarEndpoints.Me(http) is not { } me) return Results.Unauthorized();
            var n = await db.CalendarIcsFeeds.Where(f => f.UserId == me && f.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.IncludeDetails, req.IncludeDetails), ct);
            return n == 0 ? Results.NotFound() : Results.NoContent();
        });

        g.MapDelete("", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (ExternalCalendarEndpoints.Me(http) is not { } me) return Results.Unauthorized();
            await RevokeAsync(db, me, ct);
            return Results.NoContent();
        });

        // Outlook / WorldClient poll this without signing in: the token is the credential.
        app.MapGet(FeedPath + "{file}", async (string file, HttpContext http, IPopDbContext db, ExternalCalendarOptions options, CancellationToken ct) =>
        {
            var token = file.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
            var body = await RenderAsync(db, token, HostOf(options, http), DateTime.UtcNow, ct, options.PublicWebUrl);
            if (body is null) return Results.NotFound();
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Robots-Tag"] = "noindex";
            return Results.Text(body, "text/calendar; charset=utf-8");
        }).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);
        return app;
    }

    /// The owner's ICS text for an active token, or null (unknown, revoked, malformed). Records the fetch time.
    public static async Task<string?> RenderAsync(IPopDbContext db, string token, string host, DateTime nowUtc, CancellationToken ct,
        string? webUrl = null)
    {
        if (token.Length is < 20 or > 100) return null;
        var hash = HashToken(token);
        var feed = await db.CalendarIcsFeeds.FirstOrDefaultAsync(f => f.TokenHash == hash && f.RevokedAt == null, ct);
        if (feed is null || !await db.Users.AnyAsync(u => u.Id == feed.UserId && u.IsActive, ct)) return null;
        var items = await CalendarIcsWriter.LoadAsync(db, feed.UserId, nowUtc, ct);
        if (feed.LastFetchedAt is null || nowUtc - feed.LastFetchedAt > TimeSpan.FromMinutes(1))
        {
            feed.LastFetchedAt = nowUtc;
            await db.SaveChangesAsync(ct);
        }
        return CalendarIcsWriter.Write(items, feed.IncludeDetails, host, nowUtc, webUrl);
    }

    /// A new token for the user; any earlier feed is revoked (Regenerate). Details stay as they were (default Busy only).
    public static async Task<(string Raw, CalendarIcsFeed Feed)> CreateAsync(IPopDbContext db, Guid userId, CancellationToken ct)
    {
        var previous = await ActiveAsync(db, userId, ct);
        await RevokeAsync(db, userId, ct);
        var raw = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var feed = new CalendarIcsFeed
        {
            Id = Guid.NewGuid(), UserId = userId, TokenHash = HashToken(raw), IncludeDetails = previous?.IncludeDetails ?? false, CreatedAt = DateTime.UtcNow,
        };
        db.CalendarIcsFeeds.Add(feed);
        await db.SaveChangesAsync(ct);
        return (raw, feed);
    }

    public static Task<int> RevokeAsync(IPopDbContext db, Guid userId, CancellationToken ct) =>
        db.CalendarIcsFeeds.Where(f => f.UserId == userId && f.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.RevokedAt, DateTime.UtcNow), ct);

    private static Task<CalendarIcsFeed?> ActiveAsync(IPopDbContext db, Guid userId, CancellationToken ct) =>
        db.CalendarIcsFeeds.AsNoTracking().Where(f => f.UserId == userId && f.RevokedAt == null).OrderByDescending(f => f.CreatedAt).FirstOrDefaultAsync(ct);

    public static string HashToken(string raw) => ExternalCalendarSync.Sha256Hex(raw);

    public static string UrlFor(ExternalCalendarOptions options, string raw) => options.PublicWebUrl + FeedPath + raw + ".ics";

    /// The raw token is unknowable later; the preview shows the host and the last 4 characters of the hash.
    public static string Masked(ExternalCalendarOptions options, string tokenHash) => options.PublicWebUrl + FeedPath + "••••••••••••" + tokenHash[^4..] + ".ics";

    private static string HostOf(ExternalCalendarOptions options, HttpContext http) =>
        Uri.TryCreate(options.PublicWebUrl, UriKind.Absolute, out var u) ? u.Host : http.Request.Host.Host;
}
