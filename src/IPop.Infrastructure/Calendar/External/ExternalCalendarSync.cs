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
/// Color: the calendar's own Google colour ("#039be5"), null for MDaemon. Status: <see cref="ExternalCalendarStatus"/> of the last
/// sync of a picked calendar (null = never recorded, an older row). Error: a short reason when Status is failed. All three are
/// optional JSON fields, so rows written before they existed still read, and no database migration is needed.
public sealed record ExternalCalendarEntry(string Id, string Name, bool Selected, string? Color = null, string? Status = null, string? Error = null);

/// Per-calendar sync status words stored in <see cref="ExternalCalendarEntry.Status"/> (the API adds "off" for unpicked calendars).
public static class ExternalCalendarStatus
{
    public const string Synced = "synced";
    public const string Pending = "pending";
    public const string Failed = "failed";
    public const string Off = "off";
}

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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private readonly ILogger _log = (ILogger?)log ?? NullLogger.Instance;

    public static List<ExternalCalendarEntry> Calendars(ExternalCalendarAccount a) => ParseCalendars(a.CalendarsJson);

    public static List<ExternalCalendarEntry> ParseCalendars(string calendarsJson)
    {
        try { return JsonSerializer.Deserialize<List<ExternalCalendarEntry>>(calendarsJson, Json) ?? []; }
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

    /// One sync per account at a time (the 10-minute worker and "Sync now" can meet); the API runs as one replica. A change to the
    /// account's picked calendars or a disconnect takes the same lock, so it can never be overwritten by a sync that was already reading.
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();
    public static SemaphoreSlim LockFor(Guid accountId) => Locks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));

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
        // Calendars that could not be read this time (id → short reason): their mirrors stay as they are and the row says why.
        var failed = new Dictionary<string, string>();
        var colors = new Dictionary<string, string>();
        try
        {
            string secret;
            try { secret = secrets.Unprotect(account.ProtectedSecret); }
            catch (CryptographicException) { throw new ExternalAuthException("Stored credential can't be read; reconnect"); }
            if (account.Provider == ExternalCalendarProviders.Mdaemon)
            {
                foreach (var cal in selected)
                {
                    try
                    {
                        foreach (var ics in await caldav.QueryAsync(account.AccountEmail, secret, cal.Id, from, to, ct))
                            fetched.AddRange(ICalendarReader.Read(ics, account.AccountEmail).Select(e => (cal, e)));
                    }
                    catch (Exception ex) when (IsTransient(ex) && !ct.IsCancellationRequested) { NoteFailure(account, cal, ex, failed); }
                }
            }
            else if (account.Provider == ExternalCalendarProviders.Google)
            {
                if (!google.IsConfigured) return ExternalSyncOutcome.Skipped;
                var token = await google.RefreshAsync(secret, ct);
                await ReadColorsAsync(account, token, colors, ct);
                foreach (var cal in selected)
                {
                    try { fetched.AddRange((await google.ListEventsAsync(token, cal.Id, from, to, ct)).Select(e => (cal, e))); }
                    catch (Exception ex) when (IsTransient(ex) && !ct.IsCancellationRequested) { NoteFailure(account, cal, ex, failed); }
                }
            }
            else return ExternalSyncOutcome.Skipped;
        }
        catch (ExternalAuthException ex)
        {
            await InvalidateAsync(account, ex.Message, ct);
            return ExternalSyncOutcome.Invalid;
        }
        catch (Exception ex) when (IsTransient(ex) && !ct.IsCancellationRequested)
        {
            // A network or server hiccup keeps the mirrors as they are; the next pass tries again.
            _log.LogWarning("External calendar {Provider} sync failed for account {Account}: {Error}", account.Provider, account.Id, ex.Message);
            foreach (var cal in selected) failed[cal.Id] = FailureReason(ex);
            await SaveFailureAsync(account, selected, failed, colors, ct);
            return ExternalSyncOutcome.Failed;
        }
        // Every picked calendar failed: same as an account-level hiccup (nothing was read, the next pass tries again).
        if (selected.Count > 0 && failed.Count == selected.Count)
        {
            await SaveFailureAsync(account, selected, failed, colors, ct);
            return ExternalSyncOutcome.Failed;
        }
        try { if (!await ReconcileAsync(account, selected, fetched, failed, colors, from, to, ct)) return ExternalSyncOutcome.Skipped; }
        catch (DbUpdateException ex)
        {
            // Someone else wrote the same mirror key meanwhile (unique OwnerId/Source/ExternalId): start over once from the database.
            _log.LogInformation("External calendar account {Account}: reconcile conflict, retrying once ({Error})", accountId, ex.GetType().Name);
            db.ChangeTracker.Clear();
            account = await db.ExternalCalendarAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
            if (account is null || account.IsInvalid) return ExternalSyncOutcome.Skipped;
            try { if (!await ReconcileAsync(account, selected, fetched, failed, colors, from, to, ct)) return ExternalSyncOutcome.Skipped; }
            catch (DbUpdateException again)
            {
                _log.LogWarning("External calendar account {Account}: reconcile failed twice ({Error}); next pass retries", accountId, again.GetType().Name);
                db.ChangeTracker.Clear();
                return ExternalSyncOutcome.Failed;
            }
        }
        return ExternalSyncOutcome.Synced;
    }

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException or JsonException;

    /// A short, plain reason for the row of a calendar that could not be read ("Failed · Permission denied").
    public static string FailureReason(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized } => "Permission denied",
        HttpRequestException { StatusCode: >= System.Net.HttpStatusCode.InternalServerError } => "Server error",
        TaskCanceledException => "Network timeout",
        System.Xml.XmlException or JsonException => "Unexpected answer",
        _ => "Couldn't reach server",
    };

    private void NoteFailure(ExternalCalendarAccount account, ExternalCalendarEntry cal, Exception ex, Dictionary<string, string> failed)
    {
        _log.LogWarning("External calendar {Provider} account {Account}: calendar {Calendar} could not be read: {Error}",
            account.Provider, account.Id, CalendarKey(cal.Id), ex.Message);
        failed[cal.Id] = FailureReason(ex);
    }

    /// Google's calendar colours. A failed list only means the colours stay as they were.
    private async Task ReadColorsAsync(ExternalCalendarAccount account, string token, Dictionary<string, string> colors, CancellationToken ct)
    {
        try
        {
            foreach (var info in await google.ListCalendarsAsync(token, ct))
                if (info.Color is not null) colors[info.Id] = info.Color;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            _log.LogInformation("External calendar account {Account}: colours not refreshed ({Error})", account.Id, ex.GetType().Name);
        }
    }

    /// Records Failed (with a reason) on the calendars that failed and Synced on the others that were read, plus fresh colours.
    /// Only the calendars in <paramref name="read"/> get a new status, so a pick made while the sync ran is left alone.
    public static string WithStatuses(ExternalCalendarAccount account, IReadOnlyCollection<ExternalCalendarEntry> read,
        IReadOnlyDictionary<string, string> failed, IReadOnlyDictionary<string, string> colors) =>
        CalendarsToJson(Calendars(account).Select(c =>
        {
            var next = colors.TryGetValue(c.Id, out var color) ? c with { Color = color } : c;
            if (!read.Any(r => r.Id == c.Id)) return next;
            return failed.TryGetValue(c.Id, out var why)
                ? next with { Status = ExternalCalendarStatus.Failed, Error = why }
                : next with { Status = ExternalCalendarStatus.Synced, Error = null };
        }));

    private async Task SaveFailureAsync(ExternalCalendarAccount account, List<ExternalCalendarEntry> selected,
        Dictionary<string, string> failed, Dictionary<string, string> colors, CancellationToken ct)
    {
        if (await RefreshPicksAsync(account, selected, ct) is not { } current) return;
        account.CalendarsJson = WithStatuses(account, current, failed, colors);
        account.LastError = Trim($"Couldn't reach {ExternalCalendarProviders.Label(account.Provider)}. Trying again soon.", 300);
        account.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// Re-reads the account's calendars from the database just before a write and narrows what this sync read to the calendars still
    /// picked there: a calendar switched off while the sync was reading is neither re-picked, re-statused nor re-imported, and the
    /// owner's newer picks are never overwritten with the list this sync started from. Null = the account is gone.
    private async Task<List<ExternalCalendarEntry>?> RefreshPicksAsync(ExternalCalendarAccount account, List<ExternalCalendarEntry> read, CancellationToken ct)
    {
        var json = await db.ExternalCalendarAccounts.AsNoTracking().Where(a => a.Id == account.Id).Select(a => a.CalendarsJson).FirstOrDefaultAsync(ct);
        if (json is null) return null;
        account.CalendarsJson = json;
        db.Entry(account).Property(a => a.CalendarsJson).IsModified = true;
        var current = ParseCalendars(json);
        return read.Where(r => current.Any(c => c.Id == r.Id && c.Selected)).ToList();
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

    /// False when the account was removed while the sync was reading (nothing is written then).
    private async Task<bool> ReconcileAsync(ExternalCalendarAccount account, List<ExternalCalendarEntry> selected,
        List<(ExternalCalendarEntry Cal, ICalEvent Ev)> fetched, Dictionary<string, string> failed, Dictionary<string, string> colors,
        DateTime from, DateTime to, CancellationToken ct)
    {
        if (await RefreshPicksAsync(account, selected, ct) is not { } stillPicked) return false;
        selected = stillPicked;
        var desired = new Dictionary<string, (ExternalCalendarEntry Cal, ICalEvent Ev)>();
        foreach (var f in fetched.Where(f => selected.Any(c => c.Id == f.Cal.Id)))
        {
            if (f.Ev.Skip || f.Ev.EndUtc <= from || f.Ev.StartUtc >= to) continue;
            desired[ExternalIdFor(f.Cal.Id, f.Ev.Uid, f.Ev.RecurrenceId)] = f;
        }
        var source = account.Provider == ExternalCalendarProviders.Google ? CalendarSources.Google : CalendarSources.Mdaemon;
        var selectedKeys = selected.Select(c => CalendarKey(c.Id) + ":").ToList();
        var failedKeys = selected.Where(c => failed.ContainsKey(c.Id)).Select(c => CalendarKey(c.Id) + ":").ToList();
        var rows = await db.CalendarEvents.Where(e => e.ExternalAccountId == account.Id).ToListAsync(ct);
        foreach (var row in rows)
        {
            // A calendar that could not be read this time keeps what it had; the next pass tries it again.
            if (failedKeys.Any(k => row.ExternalId!.StartsWith(k, StringComparison.Ordinal))) continue;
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
        account.CalendarsJson = WithStatuses(account, selected, failed, colors);
        account.LastSyncedAt = DateTime.UtcNow;
        account.LastError = null;
        account.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// Single-line trim with a hard cap; control characters other than newlines/tabs are dropped.
    public static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var clean = new string(s.Where(c => c is '\n' or '\t' || !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : clean.Length > max ? clean[..max] : clean;
    }
}
