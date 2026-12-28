using System.Text.Json;
using IPop.Application.Calendar;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Calendar.Holidays;

/// The last sync, kept in AppSettings ("calendar.holidays.sync") so no table is needed. LastSyncedAt only moves on a good sync;
/// a failed one sets LastAttemptAt + LastError and keeps the holidays already on everyone's calendar.
public sealed record HolidaySyncStatus(DateTime? LastAttemptAt, DateTime? LastSyncedAt, string? LastError, int Count)
{
    public static readonly HolidaySyncStatus Never = new(null, null, null, 0);
}

public sealed record HolidaySyncResult(bool Ok, int Added, int Updated, int Removed, string? Error, HolidaySyncStatus Status);

/// Copies Google's public "Hari libur di Indonesia" calendar into CompanyHolidays (Source "google"). A manual all-sites row with the same
/// date and name is taken over (one row, not two); a row an admin hid stays hidden; a failed fetch never deletes anything.
public sealed class HolidaySyncService(HttpClient http, IPopDbContext db, ExternalCalendarOptions options, ILogger<HolidaySyncService> log)
{
    public const string StatusKey = "calendar.holidays.sync";
    public const string Google = "google";
    public const string Manual = "manual";

    public static async Task<HolidaySyncStatus> StatusAsync(IPopDbContext db, CancellationToken ct)
    {
        var json = await db.AppSettings.AsNoTracking().Where(s => s.Key == StatusKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(json)) return HolidaySyncStatus.Never;
        try { return JsonSerializer.Deserialize<HolidaySyncStatus>(json) ?? HolidaySyncStatus.Never; }
        catch (JsonException) { return HolidaySyncStatus.Never; }
    }

    /// One sync at a time per process: the daily worker and an admin's Sync now never merge the same rows at once.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// A feed with fewer than half the Google days already saved in its date range (and at least this many saved) is treated as
    /// cut short: nothing is changed.
    public const int TruncationMinRows = 4;

    public async Task<HolidaySyncResult> SyncAsync(CancellationToken ct, string? actorNik = null)
    {
        await Gate.WaitAsync(ct);
        try { return await SyncLockedAsync(actorNik, ct); }
        finally { Gate.Release(); }
    }

    private async Task<HolidaySyncResult> SyncLockedAsync(string? actorNik, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var before = await StatusAsync(db, ct);
        if (!ExternalCalendarOptions.IsHttpsUrl(options.HolidayIcsUrl))
            return await FailAsync(before, now, "The holiday calendar address must start with https://.", ct);
        List<FetchedHoliday> fetched;
        try
        {
            // The whole answer is read here: HttpClient.Timeout and MaxResponseContentBufferSize stop at the headers with
            // ResponseHeadersRead, and a feed that stalls mid-body would hold the gate for every sync after it.
            using var res = await http.GetAsync(options.HolidayIcsUrl, ct);
            if (!res.IsSuccessStatusCode) return await FailAsync(before, now, $"Google answered {(int)res.StatusCode}.", ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!HolidayIcs.LooksLikeIcs(text)) return await FailAsync(before, now, "Google did not send a calendar file.", ct);
            fetched = HolidayIcs.Parse(text);
            if (fetched.Count == 0) return await FailAsync(before, now, "Google's holiday calendar was empty.", ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return await FailAsync(before, now, "Google did not answer in time.", ct);
        }
        catch (HttpRequestException ex)
        {
            log.LogWarning(ex, "Holiday sync: fetch failed");
            return await FailAsync(before, now, "Could not reach Google.", ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException or IOException or System.Text.DecoderFallbackException)
        {
            log.LogWarning(ex, "Holiday sync: bad address or response");
            return await FailAsync(before, now, "Could not read Google's holiday calendar.", ct);
        }

        try
        {
            if (await LooksTruncatedAsync(fetched, ct))
                return await FailAsync(before, now, "Google's holiday calendar looked incomplete, so nothing was changed.", ct);
            var (added, updated, removed) = await MergeAsync(fetched, now, ct);
            var status = new HolidaySyncStatus(now, now, null, fetched.Count);
            await SaveStatusAsync(status, actorNik, now, ct);
            await db.SaveChangesAsync(ct);
            log.LogInformation("Holiday sync: {Count} days from Google, {Added} added, {Updated} updated, {Removed} removed", fetched.Count, added, updated, removed);
            return new HolidaySyncResult(true, added, updated, removed, null, status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Holiday sync: saving failed");
            // Drop the half-done merge so only the status row is written.
            db.ChangeTracker.Clear();
            return await FailAsync(before, now, "Could not save holidays.", ct);
        }
    }

    /// Fewer than half of the Google days already saved inside the feed's date range came back (with at least
    /// <see cref="TruncationMinRows"/> saved): the feed was cut short, so the sync must not delete the rest.
    private async Task<bool> LooksTruncatedAsync(List<FetchedHoliday> fetched, CancellationToken ct)
    {
        var from = fetched.Min(f => f.Date);
        var to = fetched.Max(f => f.Date);
        var existing = await db.CompanyHolidays.CountAsync(h => h.Source == Google && h.Date >= from && h.Date <= to, ct);
        return existing >= TruncationMinRows && fetched.Count * 2 < existing;
    }

    /// Records the failure; when even that cannot be saved (database down) the result still says so instead of throwing.
    private async Task<HolidaySyncResult> FailAsync(HolidaySyncStatus before, DateTime now, string error, CancellationToken ct)
    {
        log.LogWarning("Holiday sync failed: {Error} Keeping the holidays already saved.", error);
        var status = before with { LastAttemptAt = now, LastError = error };
        try
        {
            await SaveStatusAsync(status, null, now, ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Holiday sync: could not save the failed status either");
            db.ChangeTracker.Clear();
        }
        return new HolidaySyncResult(false, 0, 0, 0, error, status);
    }

    private async Task SaveStatusAsync(HolidaySyncStatus status, string? actorNik, DateTime now, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(status);
        var row = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == StatusKey, ct);
        if (row is null) db.AppSettings.Add(row = new AppSetting { Key = StatusKey, ValueJson = json });
        row.ValueJson = json;
        row.UpdatedAt = now;
        row.UpdatedByNik = actorNik ?? "system";
    }

    /// Matches by UID, then by date + name (trimmed, any case) among Google rows, then takes over a manual all-sites row with the same
    /// date + name. IsHidden is never touched. Google rows inside the feed's date range that Google dropped are removed unless hidden.
    private async Task<(int Added, int Updated, int Removed)> MergeAsync(List<FetchedHoliday> fetched, DateTime now, CancellationToken ct)
    {
        var rows = await db.CompanyHolidays.Where(h => h.Source == Google || (h.Source == Manual && h.SiteId == null)).ToListAsync(ct);
        var google = rows.Where(h => h.Source == Google).ToList();
        var byUid = google.Where(h => h.ExternalUid is not null).GroupBy(h => h.ExternalUid!).ToDictionary(g => g.Key, g => g.First());
        static string Key(DateTime d, string t) => d.Date.ToString("yyyyMMdd") + "|" + HolidayCalendars.TitleKey(t);
        var matched = new HashSet<Guid>();
        int added = 0, updated = 0;
        foreach (var f in fetched)
        {
            var row = byUid.GetValueOrDefault(f.Uid) is { } u && !matched.Contains(u.Id) ? u
                : google.FirstOrDefault(h => !matched.Contains(h.Id) && Key(h.Date, h.Title) == Key(f.Date, f.Title))
                ?? rows.FirstOrDefault(h => h.Source == Manual && !matched.Contains(h.Id) && Key(h.Date, h.Title) == Key(f.Date, f.Title));
            if (row is null)
            {
                db.CompanyHolidays.Add(new CompanyHoliday
                {
                    Id = Guid.NewGuid(), Date = f.Date, Title = f.Title, Kind = f.Kind, Source = Google, ExternalUid = f.Uid, CreatedAt = now,
                });
                added++;
                continue;
            }
            matched.Add(row.Id);
            if (row.Source != Google || row.ExternalUid != f.Uid || row.Date != f.Date || row.Title != f.Title || row.Kind != f.Kind)
            {
                row.Source = Google; row.ExternalUid = f.Uid; row.Date = f.Date; row.Title = f.Title; row.Kind = f.Kind;
                updated++;
            }
        }
        var from = fetched.Min(f => f.Date);
        var to = fetched.Max(f => f.Date);
        var gone = google.Where(h => !matched.Contains(h.Id) && !h.IsHidden && h.Date >= from && h.Date <= to).ToList();
        db.CompanyHolidays.RemoveRange(gone);
        return (added, updated, gone.Count);
    }
}
