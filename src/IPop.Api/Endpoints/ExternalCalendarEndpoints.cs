using System.Net.Mail;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Api.Endpoints;

/// Connected calendars (#110): MDaemon (CalDAV + App Password) and Google (OAuth, see GoogleCalendarConnectEndpoints).
/// One-way, read-only import; the owner picks calendars and whether new events are Private. Secrets never leave the server.
public static class ExternalCalendarEndpoints
{
    public const string NotConfiguredMessage = "Google Calendar is not configured by the administrator yet";

    /// Count: every event of this calendar mirrored into iPop (not just this week). Color: the calendar's Google colour (null for
    /// MDaemon). Status: synced | pending | failed | off; Error: the short reason of a failed one.
    public record CalendarDto(string Id, string Name, bool Selected, int Count, string? Color = null, string Status = ExternalCalendarStatus.Synced, string? Error = null);
    public record AccountDto(Guid Id, string Provider, string AccountEmail, IReadOnlyList<CalendarDto> Calendars, bool DefaultPrivate,
        bool IsInvalid, string? LastError, DateTime? LastSyncedAt, DateTime? InvalidatedAt);
    public record AccountsDto(IReadOnlyList<AccountDto> Accounts, bool GoogleConfigured, bool MdaemonConfigured, string? MdaemonHost);
    public record ConnectMdaemonRequest(string? Email, string? AppPassword);
    public record PatchAccountRequest(IReadOnlyList<string>? SelectedCalendarIds = null, bool? DefaultPrivate = null);

    public enum ConnectResult { Ok, InvalidInput, Rejected, Unreachable, NotConfigured, NoCalendars }

    public static IEndpointRouteBuilder MapExternalCalendarAccounts(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/calendar/external").RequireAuthorization();

        g.MapGet("/accounts", async (HttpContext http, IPopDbContext db, ICalDavClient caldav, IGoogleCalendarClient google, CancellationToken ct) =>
        {
            if (Me(http) is not { } me) return Results.Unauthorized();
            return Results.Ok(new AccountsDto(await ListAsync(db, me, ct), google.IsConfigured, caldav.BaseUrl is not null, caldav.BaseUrl?.Host));
        });

        g.MapPost("/mdaemon", async (ConnectMdaemonRequest req, HttpContext http, IPopDbContext db, ICalDavClient caldav,
            ExternalCalendarSecrets secrets, ExternalCalendarSync sync, IMemoryCache cache, IRealtime realtime, CancellationToken ct) =>
        {
            if (Me(http) is not { } me) return Results.Unauthorized();
            // Each attempt is a Basic login at MDaemon: cap them so a typo loop cannot lock the mailbox.
            if (!Throttle(cache, $"extcal:connect:{me}", 5, TimeSpan.FromMinutes(15)))
                return Results.Json(new { code = "rate_limited", message = "Too many tries. Wait a few minutes and try again." }, statusCode: 429);
            var (result, account) = await ConnectMdaemonAsync(db, caldav, secrets, me, req.Email, req.AppPassword, ct);
            if (result != ConnectResult.Ok) return ConnectError(result);
            await sync.SyncAsync(account!.Id, ct);
            await MeetingEndpoints.NotifyCalendarChangedAsync(db, realtime, [me], ct);
            return Results.Ok(await OneAsync(db, me, account.Id, ct));
        });

        g.MapPatch("/accounts/{id:guid}", async (Guid id, PatchAccountRequest req, HttpContext http, IPopDbContext db, ExternalCalendarSync sync,
            IRealtime realtime, CancellationToken ct) =>
        {
            if (Me(http) is not { } me) return Results.Unauthorized();
            var (found, resync) = await PatchAsync(db, me, id, req, ct);
            if (!found) return Results.NotFound();
            if (resync) await sync.SyncAsync(id, ct);
            await MeetingEndpoints.NotifyCalendarChangedAsync(db, realtime, [me], ct);
            return Results.Ok(await OneAsync(db, me, id, ct));
        });

        g.MapPost("/accounts/{id:guid}/sync", async (Guid id, HttpContext http, IPopDbContext db, ExternalCalendarSync sync,
            IMemoryCache cache, IRealtime realtime, CancellationToken ct) =>
        {
            if (Me(http) is not { } me) return Results.Unauthorized();
            var account = await db.ExternalCalendarAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id && a.UserId == me, ct);
            if (account is null) return Results.NotFound();
            if (account.IsInvalid)
                return Results.Json(account.Provider == ExternalCalendarProviders.Google
                    ? new { code = "stopped", message = "Google sync has stopped. Disconnect this account to remove it." }
                    : new { code = "reconnect", message = "Reconnect this account first." }, statusCode: 409);
            if (!Throttle(cache, $"extcal:sync:{id}", 1, TimeSpan.FromSeconds(60)))
                return Results.Json(new { code = "rate_limited", message = "Synced a moment ago. Try again in a minute." }, statusCode: 429);
            await sync.SyncAsync(id, ct);
            await MeetingEndpoints.NotifyCalendarChangedAsync(db, realtime, [me], ct);
            return Results.Ok(await OneAsync(db, me, id, ct));
        });

        g.MapDelete("/accounts/{id:guid}", async (Guid id, HttpContext http, IPopDbContext db, IGoogleCalendarClient google,
            ExternalCalendarSecrets secrets, IRealtime realtime, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (Me(http) is not { } me) return Results.Unauthorized();
            var account = await db.ExternalCalendarAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id && a.UserId == me, ct);
            if (account is null) return Results.NotFound();
            if (account.Provider == ExternalCalendarProviders.Google && google.IsConfigured)
            {
                try { await google.RevokeAsync(secrets.Unprotect(account.ProtectedSecret), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logs.CreateLogger("ExternalCalendar").LogInformation("Google revoke skipped for account {Account}: {Error}", id, ex.GetType().Name);
                }
            }
            await DisconnectAsync(db, me, id, ct);
            await MeetingEndpoints.NotifyCalendarChangedAsync(db, realtime, [me], ct);
            return Results.NoContent();
        });
        return app;
    }

    internal static Guid? Me(HttpContext http) => IPop.Api.Auth.CurrentUser.IdFromToken(http.User);

    /// Fixed-window counter per key (single API replica, so memory is enough).
    internal static bool Throttle(IMemoryCache cache, string key, int limit, TimeSpan window)
    {
        lock (ThrottleLock)
        {
            if (!cache.TryGetValue(key, out ThrottleWindow? w) || w is null)
            {
                cache.Set(key, new ThrottleWindow { Count = 1 }, window);
                return true;
            }
            if (w.Count >= limit) return false;
            w.Count++;
            return true;
        }
    }

    private static readonly object ThrottleLock = new();
    private sealed class ThrottleWindow { public int Count; }

    private static IResult ConnectError(ConnectResult r) => r switch
    {
        ConnectResult.InvalidInput => Results.Json(new { code = "invalid", message = "Enter your office email and an App Password." }, statusCode: 422),
        ConnectResult.Rejected => Results.Json(new { code = "rejected", message = "Outlook Calendar rejected the email or App Password. Check them and try again." }, statusCode: 422),
        ConnectResult.NotConfigured => Results.Json(new { code = "not_configured", message = "Outlook Calendar is not configured by the administrator yet." }, statusCode: 409),
        ConnectResult.NoCalendars => Results.Json(new { code = "no_calendars", message = "This Outlook Calendar account has no calendars to import." }, statusCode: 422),
        _ => Results.Json(new { code = "unreachable", message = "Couldn't reach Outlook Calendar. Try again in a moment." }, statusCode: 502),
    };

    /// Checks the App Password against MDaemon (discovery), then stores it encrypted. Reconnecting the same email
    /// replaces the secret, clears the invalid flag and keeps the calendars the user had picked.
    public static async Task<(ConnectResult, ExternalCalendarAccount?)> ConnectMdaemonAsync(IPopDbContext db, ICalDavClient caldav,
        ExternalCalendarSecrets secrets, Guid userId, string? email, string? appPassword, CancellationToken ct)
    {
        email = email?.Trim();
        if (string.IsNullOrEmpty(email) || email.Length > 320 || !MailAddress.TryCreate(email, out var addr) || string.IsNullOrEmpty(appPassword) || appPassword.Length > 256)
            return (ConnectResult.InvalidInput, null);
        email = addr.Address.Trim().ToLowerInvariant();   // one row per mailbox whatever the casing (unique index)   // "Name <a@b.id>" → "a@b.id"
        if (caldav.BaseUrl is null) return (ConnectResult.NotConfigured, null);
        IReadOnlyList<CalDavCollection> found;
        try { found = await caldav.DiscoverAsync(email, appPassword, ct); }
        catch (ExternalAuthException) { return (ConnectResult.Rejected, null); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException && !ct.IsCancellationRequested)
        { return (ConnectResult.Unreachable, null); }
        var collections = found.Where(c => c.Events).ToList();
        if (collections.Count == 0) return (ConnectResult.NoCalendars, null);

        var account = await db.ExternalCalendarAccounts.FirstOrDefaultAsync(a => a.UserId == userId && a.Provider == ExternalCalendarProviders.Mdaemon
            && a.AccountEmail == email, ct);
        var previous = account is null ? [] : ExternalCalendarSync.Calendars(account);
        var main = collections.FirstOrDefault(c => c.Name.Equals("Calendar", StringComparison.OrdinalIgnoreCase)) ?? collections[0];
        var calendars = collections.Select(c =>
        {
            var before = previous.FirstOrDefault(p => p.Id == c.Href);
            var selected = before?.Selected ?? (previous.Count == 0 && c == main);
            return new ExternalCalendarEntry(c.Href, c.Name, selected, null, selected ? before?.Status ?? ExternalCalendarStatus.Pending : null, before?.Error);
        }).ToList();
        var now = DateTime.UtcNow;
        if (account is null)
        {
            account = new ExternalCalendarAccount
            {
                Id = Guid.NewGuid(), UserId = userId, Provider = ExternalCalendarProviders.Mdaemon, AccountEmail = email,
                ProtectedSecret = "", CreatedAt = now,
            };
            db.ExternalCalendarAccounts.Add(account);
        }
        account.ProtectedSecret = secrets.Protect(appPassword);
        account.CalendarsJson = ExternalCalendarSync.CalendarsToJson(calendars);
        account.IsInvalid = false; account.InvalidatedAt = null; account.LastError = null; account.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return (ConnectResult.Ok, account);
    }

    /// Picks calendars and the Private default. Deselected calendars lose their mirrors at once; switching the default
    /// moves the account's existing mirrors to it too. Returns (found, needs a sync for newly picked calendars).
    public static async Task<(bool Found, bool Resync)> PatchAsync(IPopDbContext db, Guid userId, Guid id, PatchAccountRequest req, CancellationToken ct)
    {
        // Same per-account lock as a sync: a pick made while a sync is reading waits for it, so the sync can never write the old picks
        // back or re-import the mirrors this call just deleted.
        var gate = ExternalCalendarSync.LockFor(id);
        await gate.WaitAsync(ct);
        try { return await PatchLockedAsync(db, userId, id, req, ct); }
        finally { gate.Release(); }
    }

    private static async Task<(bool Found, bool Resync)> PatchLockedAsync(IPopDbContext db, Guid userId, Guid id, PatchAccountRequest req, CancellationToken ct)
    {
        var account = await db.ExternalCalendarAccounts.FirstOrDefaultAsync(a => a.Id == id && a.UserId == userId, ct);
        if (account is null) return (false, false);
        var resync = false;
        if (req.SelectedCalendarIds is { } ids)
        {
            var before = ExternalCalendarSync.Calendars(account);
            // A newly picked calendar waits for its first sync ("Pending"); an unpicked one has no status.
            var after = before.Select(c => ids.Contains(c.Id)
                ? c with { Selected = true, Status = c.Selected ? c.Status : ExternalCalendarStatus.Pending, Error = c.Selected ? c.Error : null }
                : c with { Selected = false, Status = null, Error = null }).ToList();
            resync = after.Any(c => c.Selected && !before.Any(b => b.Id == c.Id && b.Selected));
            account.CalendarsJson = ExternalCalendarSync.CalendarsToJson(after);
            var dropped = after.Where(c => !c.Selected).Select(c => ExternalCalendarSync.CalendarKey(c.Id) + ":").ToList();
            if (dropped.Count > 0)
            {
                var rows = await db.CalendarEvents.Where(e => e.ExternalAccountId == id).ToListAsync(ct);
                db.CalendarEvents.RemoveRange(rows.Where(r => dropped.Any(k => r.ExternalId!.StartsWith(k, StringComparison.Ordinal))));
            }
        }
        if (req.DefaultPrivate is { } priv && priv != account.DefaultPrivate)
        {
            account.DefaultPrivate = priv;
            var visibility = priv ? CalendarVisibility.Private : CalendarVisibility.Busy;
            await db.CalendarEvents.Where(e => e.ExternalAccountId == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Visibility, visibility), ct);
        }
        account.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return (true, resync && !account.IsInvalid);
    }

    /// Removes the account and every mirror it made.
    public static async Task<bool> DisconnectAsync(IPopDbContext db, Guid userId, Guid id, CancellationToken ct)
    {
        if (!await db.ExternalCalendarAccounts.AnyAsync(a => a.Id == id && a.UserId == userId, ct)) return false;
        var gate = ExternalCalendarSync.LockFor(id);
        await gate.WaitAsync(ct);
        try
        {
            await db.CalendarEvents.Where(e => e.ExternalAccountId == id).ExecuteDeleteAsync(ct);
            await db.ExternalCalendarAccounts.Where(a => a.Id == id).ExecuteDeleteAsync(ct);
            return true;
        }
        finally { gate.Release(); }
    }

    public static async Task<List<AccountDto>> ListAsync(IPopDbContext db, Guid userId, CancellationToken ct)
    {
        var accounts = await db.ExternalCalendarAccounts.AsNoTracking().Where(a => a.UserId == userId)
            .OrderBy(a => a.Provider == ExternalCalendarProviders.Mdaemon ? 0 : 1).ThenBy(a => a.CreatedAt).ToListAsync(ct);
        var ids = accounts.Select(a => a.Id).ToList();
        // Every mirrored event of a calendar (its ExternalId starts with the calendar's key), not only this week's.
        var counts = (await db.CalendarEvents.AsNoTracking()
                .Where(e => e.ExternalAccountId != null && ids.Contains(e.ExternalAccountId.Value))
                .Select(e => new { e.ExternalAccountId, e.ExternalId }).ToListAsync(ct))
            .GroupBy(e => (e.ExternalAccountId!.Value, e.ExternalId![..Math.Min(10, e.ExternalId.Length)]))
            .ToDictionary(g => g.Key, g => g.Count());
        return accounts.Select(a => new AccountDto(a.Id, a.Provider, a.AccountEmail,
            ExternalCalendarSync.Calendars(a).Select(c => new CalendarDto(c.Id, c.Name, c.Selected,
                counts.GetValueOrDefault((a.Id, ExternalCalendarSync.CalendarKey(c.Id))), c.Color, StatusOf(a, c), c.Selected ? c.Error : null)).ToList(),
            a.DefaultPrivate, a.IsInvalid, a.LastError, a.LastSyncedAt, a.InvalidatedAt)).ToList();
    }

    /// off (not picked) | the recorded status | pending until the account has synced once, synced for rows older than the status field.
    internal static string StatusOf(ExternalCalendarAccount a, ExternalCalendarEntry c) =>
        !c.Selected ? ExternalCalendarStatus.Off : c.Status ?? (a.LastSyncedAt is null ? ExternalCalendarStatus.Pending : ExternalCalendarStatus.Synced);

    private static async Task<AccountDto?> OneAsync(IPopDbContext db, Guid userId, Guid id, CancellationToken ct) =>
        (await ListAsync(db, userId, ct)).FirstOrDefault(a => a.Id == id);
}
