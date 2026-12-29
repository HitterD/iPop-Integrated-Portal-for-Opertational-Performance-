using System.Security.Cryptography;
using System.Text;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Api.Endpoints;

/// Google sign-in (#110), reconnect only (owner, 29 Dec 2026): iPop offers no new Google connections, so both steps
/// work only for a Google account the user already has here; Disconnect ends that for good.
/// OAuth 2.0 authorization code + PKCE (S256), calendar.readonly, offline access.
/// iPop signs in with a bearer token, so a browser redirect cannot carry it: /start is called with the token and
/// returns Google's URL; the pending sign-in (state → user, code_verifier) lives 10 minutes in memory, single use,
/// and is also bound to the browser that started it by an HttpOnly cookie, checked again on /callback.
public static class GoogleCalendarConnectEndpoints
{
    public const string BindCookie = "ipop_gcal_bind";
    public const string CookiePath = "/api/calendar/connect/google";
    public const string NoNewMessage = "Google Calendar can't be added any more. Connect your office calendar (MDaemon) instead.";
    private static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(10);

    public sealed record Pending(Guid UserId, string CodeVerifier, string BindHash);

    public static IEndpointRouteBuilder MapGoogleCalendarConnect(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/calendar/connect/google/start", async (HttpContext http, IPopDbContext db, IGoogleCalendarClient google,
            IMemoryCache cache, CancellationToken ct) =>
        {
            if (ExternalCalendarEndpoints.Me(http) is not { } me) return Results.Unauthorized();
            if (!google.IsConfigured)
                return Results.Json(new { code = "not_configured", message = ExternalCalendarEndpoints.NotConfiguredMessage }, statusCode: 409);
            if (!await CanReconnectAsync(db, me, ct))
                return Results.Json(new { code = "no_new_google", message = NoNewMessage }, statusCode: 403);
            var (state, verifier, challenge, bind) = NewPending();
            cache.Set(Key(state), new Pending(me, verifier, Hash(bind)), PendingTtl);
            http.Response.Cookies.Append(BindCookie, bind, new CookieOptions
            {
                HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = CookiePath, MaxAge = PendingTtl, IsEssential = true,
            });
            return Results.Ok(new { url = google.AuthorizeUrl(state, challenge) });
        }).RequireAuthorization();

        app.MapGet("/api/calendar/connect/google/callback", async (string? code, string? state, string? error, HttpContext http,
            IPopDbContext db, IGoogleCalendarClient google, ExternalCalendarSecrets secrets, ExternalCalendarSync sync, IMemoryCache cache,
            ExternalCalendarOptions options, IRealtime realtime, ILoggerFactory logs, CancellationToken ct) =>
        {
            var back = options.PublicWebUrl + "/calendar?settings=";
            var pending = TakePending(cache, state, http.Request.Cookies[BindCookie]);
            http.Response.Cookies.Delete(BindCookie, new CookieOptions { Path = CookiePath, Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax });
            if (pending is null) return Results.Redirect(back + "google-expired");
            if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code)) return Results.Redirect(back + "google-cancelled");
            if (!google.IsConfigured) return Results.Redirect(back + "google-error");
            try
            {
                var (refresh, access) = await google.ExchangeCodeAsync(code, pending.CodeVerifier, ct);
                if (string.IsNullOrEmpty(refresh)) return Results.Redirect(back + "google-error");
                var calendars = await google.ListCalendarsAsync(access, ct);
                var account = await SaveAsync(db, secrets, pending.UserId, refresh, calendars, ct);
                // Another Google account at the consent screen: nothing stored. Not revoked, a colleague may be connected with it.
                if (account is null) return Results.Redirect(back + "google-other-account");
                await sync.SyncAsync(account.Id, ct);
                await MeetingEndpoints.NotifyCalendarChangedAsync(db, realtime, [pending.UserId], ct);
                return Results.Redirect(back + "connected");
            }
            catch (Exception ex) when (ex is HttpRequestException or ExternalAuthException or TaskCanceledException or System.Text.Json.JsonException
                && !ct.IsCancellationRequested)
            {
                logs.CreateLogger("ExternalCalendar").LogWarning("Google Calendar connect failed: {Error}", ex.GetType().Name);
                return Results.Redirect(back + "google-error");
            }
        }).AllowAnonymous();
        return app;
    }

    /// state, PKCE verifier (43 chars), S256 challenge and the browser-binding nonce, all from a CSPRNG.
    public static (string State, string Verifier, string Challenge, string Bind) NewPending()
    {
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var bind = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (state, verifier, challenge, bind);
    }

    /// The pending sign-in for this state, once: removed whatever happens; null unless the cookie matches too.
    public static Pending? TakePending(IMemoryCache cache, string? state, string? bindCookie)
    {
        if (string.IsNullOrEmpty(state) || state.Length > 200 || !cache.TryGetValue(Key(state), out Pending? p) || p is null) return null;
        cache.Remove(Key(state));
        if (string.IsNullOrEmpty(bindCookie)) return null;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(bindCookie)), Encoding.ASCII.GetBytes(p.BindHash)) ? p : null;
    }

    /// Only someone who still has a Google account connected may sign in with Google again.
    public static Task<bool> CanReconnectAsync(IPopDbContext db, Guid userId, CancellationToken ct) =>
        db.ExternalCalendarAccounts.AnyAsync(a => a.UserId == userId && a.Provider == ExternalCalendarProviders.Google, ct);

    /// Saves the Google account by its primary calendar id (the account email). Keeps earlier picks; the primary
    /// calendar is picked on first connect. Without <paramref name="allowNew"/> (the callback) it only updates this
    /// user's row for that very account and returns null otherwise.
    public static async Task<ExternalCalendarAccount?> SaveAsync(IPopDbContext db, ExternalCalendarSecrets secrets, Guid userId, string refreshToken,
        IReadOnlyList<GoogleCalendarInfo> calendars, CancellationToken ct, bool allowNew = false)
    {
        var primary = calendars.FirstOrDefault(c => c.Primary);
        if (primary is null) return null;
        var email = (primary.Id.Length > 320 ? primary.Id[..320] : primary.Id).Trim().ToLowerInvariant();
        var account = await db.ExternalCalendarAccounts.FirstOrDefaultAsync(a => a.UserId == userId && a.Provider == ExternalCalendarProviders.Google
            && a.AccountEmail == email, ct);
        if (account is null && !allowNew) return null;
        var previous = account is null ? [] : ExternalCalendarSync.Calendars(account);
        var list = calendars.Select(c =>
        {
            var before = previous.FirstOrDefault(p => p.Id == c.Id);
            var selected = before?.Selected ?? (previous.Count == 0 && c.Primary);
            return new ExternalCalendarEntry(c.Id, c.Primary ? "Personal" : c.Name, selected, c.Color ?? before?.Color,
                selected ? before?.Status ?? ExternalCalendarStatus.Pending : null, before?.Error);
        }).ToList();
        var now = DateTime.UtcNow;
        if (account is null)
        {
            account = new ExternalCalendarAccount
            {
                Id = Guid.NewGuid(), UserId = userId, Provider = ExternalCalendarProviders.Google, AccountEmail = email, ProtectedSecret = "", CreatedAt = now,
            };
            db.ExternalCalendarAccounts.Add(account);
        }
        account.ProtectedSecret = secrets.Protect(refreshToken);
        account.CalendarsJson = ExternalCalendarSync.CalendarsToJson(list);
        account.IsInvalid = false; account.InvalidatedAt = null; account.LastError = null; account.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return account;
    }

    private static string Key(string state) => "gcal-oauth:" + state;
    private static string Hash(string s) => ExternalCalendarSync.Sha256Hex(s);
    private static string Base64Url(byte[] b) => WebEncoders.Base64UrlEncode(b);
}
