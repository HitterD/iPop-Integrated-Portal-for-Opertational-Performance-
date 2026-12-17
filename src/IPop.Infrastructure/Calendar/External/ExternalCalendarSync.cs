using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IPop.Infrastructure.Calendar.External;

/// One calendar of a connected account, as stored in <see cref="ExternalCalendarAccount.CalendarsJson"/>.
public sealed record ExternalCalendarEntry(string Id, string Name, bool Selected);

public enum ExternalSyncOutcome { Synced, Invalid, Failed, Skipped }

/// Encrypts App Passwords and refresh tokens at rest (Data Protection, key ring in the DB, PFX-protected in prod).
public sealed class ExternalCalendarSecrets(IDataProtectionProvider dp)
{
    public const string Purpose = "IPop.ExternalCalendar.v1";
    private IDataProtector Protector => dp.CreateProtector(Purpose);
    public string Protect(string secret) => Protector.Protect(secret);
    public string Unprotect(string protectedSecret) => Protector.Unprotect(protectedSecret);
}

/// One-way import of a connected account into read-only CalendarEvent mirrors (#110), window −7..+84 days.
/// A rejected credential (CalDAV 401 / Google invalid_grant) stops the account at once and deletes every mirror
/// of it (owner decision): the user sees "Reconnect needed" and nothing stale stays on anyone's free/busy.
public sealed class ExternalCalendarSync(IPopDbContext db, ICalDavClient caldav, IGoogleCalendarClient google,
    ExternalCalendarSecrets secrets, ILogger<ExternalCalendarSync>? log = null)
{
    public const int PastDays = 7;
    public const int AheadDays = 84;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ILogger _log = (ILogger?)log ?? NullLogger.Instance;

    public static List<ExternalCalendarEntry> Calendars(ExternalCalendarAccount a)
    {
        try { return JsonSerializer.Deserialize<List<ExternalCalendarEntry>>(a.CalendarsJson, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// The CalendarsJson column limit (an account with hundreds of Google calendars must not fail to save).
    public const int MaxCalendarsJson = 16000;

    /// Serialised calendars that always fit the column: unpicked calendars are dropped from the end first, then picked ones.
    public static string CalendarsToJson(IEnumerable<ExternalCalendarEntry> list)
    {
        var items = list.Where(c => c.Id.Length <= 1000).ToList();
        var json = JsonSerializer.Serialize(items, Json);
        while (json.Length > MaxCalendarsJson && items.Count > 0)
        {
            var drop = items.FindLastIndex(c => !c.Selected);
            items.RemoveAt(drop >= 0 ? drop : items.Count - 1);
            json = JsonSerializer.Serialize(items, Json);
        }
        return json;
    }

    /// Stable per (calendar, UID, occurrence): readable when it fits the column, else a SHA-256 of it.
    public static string ExternalIdFor(string calendarId, string uid, string? recurrenceId)
    {
        var key = CalendarKey(calendarId);
        var raw = $"{key}:{uid}" + (recurrenceId is null ? "" : "@" + recurrenceId);
        return raw.Length <= 512 ? raw : $"{key}:h:{Sha256Hex(raw)}";
    }

    /// A short prefix that ties a mirror to the calendar it came from.
    public static string CalendarKey(string calendarId) => Sha256Hex(calendarId)[..10];

    public static string Sha256Hex(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    /// One sync per account at a time (the 10-minute worker and "Sync now" can meet); the API runs as one replica.
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();
    internal static SemaphoreSlim LockFor(Guid accountId) => Locks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));

    public async Task<ExternalSyncOutcome> SyncAsync(Guid accountId, CancellationToken ct)
    {
        var gate = LockFor(accountId);
        await gate.WaitAsync(ct);
        try { return await SyncLockedAsync(accountId, ct); }
        finally { gate.Release(); }
    }

    private async Task<ExternalSyncOutcome> SyncLockedAsync(Guid accountId, CancellationToken ct)
    {
        var account = await db.ExternalCalendarAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null || account.IsInvalid) return ExternalSyncOutcome.Skipped;
        var from = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(-PastDays), DateTimeKind.Utc);
        var to = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(AheadDays + 1), DateTimeKind.Utc);
        var selected = Calendars(account).Where(c => c.Selected).ToList();
        var fetched = new List<(ExternalCalendarEntry Cal, ICalEvent Ev)>();
        try
        {
            string secret;
            try { secret = secrets.Unprotect(account.ProtectedSecret); }
            catch (CryptographicException) { throw new ExternalAuthException("Stored credential can't be read; reconnect"); }
            if (account.Provider == ExternalCalendarProviders.Mdaemon)
            {
                foreach (var cal in selected)
                    foreach (var ics in await caldav.QueryAsync(account.AccountEmail, secret, cal.Id, from, to, ct))
                        fetched.AddRange(ICalendarReader.Read(ics, account.AccountEmail).Select(e => (cal, e)));
            }
            else if (account.Provider == ExternalCalendarProviders.Google)
            {
                if (!google.IsConfigured) return ExternalSyncOutcome.Skipped;
                var token = await google.RefreshAsync(secret, ct);
                foreach (var cal in selected)
                    fetched.AddRange((await google.ListEventsAsync(token, cal.Id, from, to, ct)).Select(e => (cal, e)));
            }
            else return ExternalSyncOutcome.Skipped;
        }
        catch (ExternalAuthException ex)
        {
            await InvalidateAsync(account, ex.Message, ct);
            return ExternalSyncOutcome.Invalid;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException or JsonException
            && !ct.IsCancellationRequested)
        {
            // A network or server hiccup keeps the mirrors as they are; the next pass tries again.
            _log.LogWarning("External calendar {Provider} sync failed for account {Account}: {Error}", account.Provider, account.Id, ex.Message);
            account.LastError = Trim($"Couldn't reach {ExternalCalendarProviders.Label(account.Provider)}. Trying again soon.", 300);
            account.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return ExternalSyncOutcome.Failed;
        }
        try { await ReconcileAsync(account, selected, fetched, from, to, ct); }
        catch (DbUpdateException ex)
        {
            // Someone else wrote the same mirror key meanwhile (unique OwnerId/Source/ExternalId): start over once from the database.
            _log.LogInformation("External calendar account {Account}: reconcile conflict, retrying once ({Error})", accountId, ex.GetType().Name);
            db.ChangeTracker.Clear();
            account = await db.ExternalCalendarAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
            if (account is null || account.IsInvalid) return ExternalSyncOutcome.Skipped;
            try { await ReconcileAsync(account, selected, fetched, from, to, ct); }
            catch (DbUpdateException again)
            {
                _log.LogWarning("External calendar account {Account}: reconcile failed twice ({Error}); next pass retries", accountId, again.GetType().Name);
                db.ChangeTracker.Clear();
                return ExternalSyncOutcome.Failed;
            }
        }
        return ExternalSyncOutcome.Synced;
    }

    /// Stops the account and removes every mirror it made (CalDAV 401 / Google invalid_grant).
    public async Task InvalidateAsync(ExternalCalendarAccount account, string reason, CancellationToken ct)
    {
        account.IsInvalid = true;
        account.InvalidatedAt = DateTime.UtcNow;
        account.LastError = Trim(reason, 300);
        account.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await db.CalendarEvents.Where(e => e.ExternalAccountId == account.Id).ExecuteDeleteAsync(ct);
        _log.LogInformation("External calendar account {Account} ({Provider}) invalidated; mirrors removed", account.Id, account.Provider);
    }

    private async Task ReconcileAsync(ExternalCalendarAccount account, List<ExternalCalendarEntry> selected,
        List<(ExternalCalendarEntry Cal, ICalEvent Ev)> fetched, DateTime from, DateTime to, CancellationToken ct)
    {
        var desired = new Dictionary<string, (ExternalCalendarEntry Cal, ICalEvent Ev)>();
        foreach (var f in fetched)
        {
            if (f.Ev.Skip || f.Ev.EndUtc <= from || f.Ev.StartUtc >= to) continue;
            desired[ExternalIdFor(f.Cal.Id, f.Ev.Uid, f.Ev.RecurrenceId)] = f;
        }
        var source = account.Provider == ExternalCalendarProviders.Google ? CalendarSources.Google : CalendarSources.Mdaemon;
        var selectedKeys = selected.Select(c => CalendarKey(c.Id) + ":").ToList();
        var rows = await db.CalendarEvents.Where(e => e.ExternalAccountId == account.Id).ToListAsync(ct);
        foreach (var row in rows)
        {
            var inWindow = row.StartAt < to && row.EndAt > from;
            var calendarKept = selectedKeys.Any(k => row.ExternalId!.StartsWith(k, StringComparison.Ordinal));
            if (!calendarKept || (inWindow && !desired.ContainsKey(row.ExternalId!)) || row.EndAt <= from) db.CalendarEvents.Remove(row);
        }
        var byId = rows.ToDictionary(r => r.ExternalId!);
        // Another of the user's accounts may already mirror the same key (same source, owner): the unique index forbids a twin.
        var taken = (await db.CalendarEvents.AsNoTracking()
            .Where(e => e.OwnerId == account.UserId && e.Source == source && e.ExternalAccountId != account.Id)
            .Select(e => e.ExternalId!).ToListAsync(ct)).ToHashSet();
        var defaultVisibility = account.DefaultPrivate ? CalendarVisibility.Private : CalendarVisibility.Busy;
        foreach (var (externalId, (cal, ev)) in desired)
        {
            if (!byId.TryGetValue(externalId, out var row))
            {
                if (taken.Contains(externalId)) continue;
                row = new CalendarEvent
                {
                    Id = Guid.NewGuid(), OwnerId = account.UserId, Title = "", Type = "kerja", Source = source, ExternalId = externalId,
                    ExternalAccountId = account.Id, Visibility = defaultVisibility, CreatedAt = DateTime.UtcNow,
                };
                db.CalendarEvents.Add(row);
            }
            row.Title = Trim(ev.Summary, 300) ?? "(no title)";
            row.Location = Trim(ev.Location, 300);
            row.Notes = Trim(ev.Description, 4000);
            row.StartAt = ev.StartUtc;
            row.EndAt = ev.EndUtc;
            row.AllDay = ev.AllDay;
            row.IsFree = ev.Transparent;
            row.ExternalCalendarName = Trim(cal.Name, 200);
            row.ReminderMinutes = null;
        }
        account.LastSyncedAt = DateTime.UtcNow;
        account.LastError = null;
        account.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// Single-line trim with a hard cap; control characters other than newlines/tabs are dropped.
    public static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var clean = new string(s.Where(c => c is '\n' or '\t' || !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : clean.Length > max ? clean[..max] : clean;
    }
}
