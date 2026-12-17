using System.Text.Json;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.Holidays;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// National holidays and cuti bersama (synced daily from Google's public "Hari libur di Indonesia") plus company days off typed by an
/// admin (all sites or one site). Everyone lists the ones that apply to them; admins add/remove company days, hide/show Google days and
/// press Sync now (Admin → Holidays). Find a time skips national and company days, never cuti bersama.
public static class CalendarHolidayEndpoints
{
    public record HolidayDto(Guid Id, DateTime Date, string Title, string Kind);
    public record SaveHolidayRequest(DateTime Date, string? Title, string? Kind, Guid? SiteId = null);

    public const int MinYear = 2000, MaxYear = 2100;

    /// A year the holiday lists accept (2000–2100); anything else gets 422, never a 500 from DateTime.
    public static bool ValidYear(int? year) => year is null or >= MinYear and <= MaxYear;

    public static int SafeYear(int year) => Math.Clamp(year, MinYear, MaxYear);

    private static IResult BadYear() =>
        Results.Json(new { code = "invalid_year", message = $"Pick a year from {MinYear} to {MaxYear}." }, statusCode: 422);

    public static IEndpointRouteBuilder MapCalendarHolidays(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/calendar/holidays", async (int? year, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (!ValidYear(year)) return BadYear();
            var nik = http.User.FindFirst("nik")?.Value;
            var site = await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => u.SiteId).FirstOrDefaultAsync(ct);
            return Results.Ok(await ListAsync(db, year ?? DateTime.UtcNow.Year, site, ct));
        }).RequireAuthorization();

        var admin = app.MapGroup("/api/admin/calendar/holidays").RequireAuthorization("AdminOnly");
        admin.MapGet("/", async (int? year, IPopDbContext db, CancellationToken ct) =>
            ValidYear(year) ? Results.Ok(await CalendarHolidayAdmin.PageAsync(db, year ?? DateTime.UtcNow.Year, ct)) : BadYear());
        admin.MapPost("/", async (SaveHolidayRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var title = req.Title?.Trim() ?? "";
            if (title.Length is 0 or > 120) return Results.Json(new { code = "invalid_title", message = "Give the holiday a name (max 120 characters)." }, statusCode: 422);
            if (req.SiteId is { } sid && !await db.Sites.AnyAsync(s => s.Id == sid, ct))
                return Results.Json(new { code = "invalid_site", message = "That site no longer exists." }, statusCode: 422);
            var date = DateTime.SpecifyKind(req.Date.Date, DateTimeKind.Utc);
            if (!ValidYear(date.Year)) return BadYear();
            var key = title.ToLower();
            if (await db.CompanyHolidays.AnyAsync(h => h.Date == date && h.Title.ToLower() == key && (h.SiteId == null || h.SiteId == req.SiteId), ct))
                return Results.Json(new { code = "duplicate", message = "That holiday is already on the calendar." }, statusCode: 409);
            var nik = http.User.FindFirst("nik")?.Value;
            var me = await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
            var kind = req.Kind is HolidayQueries.National or HolidayQueries.Cuti ? req.Kind : HolidayQueries.Company;
            var h = new CompanyHoliday
            {
                Id = Guid.NewGuid(), Date = date, Title = title, Kind = kind, Source = HolidaySyncService.Manual, SiteId = req.SiteId,
                CreatedById = me, CreatedAt = DateTime.UtcNow,
            };
            db.CompanyHolidays.Add(h);
            Audit(db, nik, "calendar.holiday.add", h, new { date = date.ToString("yyyy-MM-dd"), title, kind, siteId = req.SiteId });
            await db.SaveChangesAsync(ct);
            return Results.Ok(await CalendarHolidayAdmin.PageAsync(db, date.Year, ct));
        });
        admin.MapDelete("/{id:guid}", async (Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var h = await db.CompanyHolidays.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (h is null) return Results.NotFound();
            if (h.Source == HolidaySyncService.Google)
                return Results.Json(new { code = "google_holiday", message = "Holidays from Google come back with the next sync. Hide it instead." }, statusCode: 409);
            db.CompanyHolidays.Remove(h);
            Audit(db, http.User.FindFirst("nik")?.Value, "calendar.holiday.remove", h, new { date = h.Date.ToString("yyyy-MM-dd"), h.Title, h.SiteId });
            await db.SaveChangesAsync(ct);
            return Results.Ok(await CalendarHolidayAdmin.PageAsync(db, h.Date.Year, ct));
        });
        admin.MapPost("/{id:guid}/hide", (Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) => SetHiddenAsync(id, true, http, db, ct));
        admin.MapPost("/{id:guid}/show", (Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) => SetHiddenAsync(id, false, http, db, ct));
        admin.MapPost("/sync", async (int? year, HttpContext http, HolidaySyncService sync, IPopDbContext db, CancellationToken ct) =>
        {
            if (!ValidYear(year)) return BadYear();
            var nik = http.User.FindFirst("nik")?.Value;
            var result = await sync.SyncAsync(ct, nik);
            db.AuditLogs.Add(new AuditLog
            {
                ActorNik = nik, Action = "calendar.holiday.sync", Entity = "CompanyHoliday", EntityId = HolidaySyncService.StatusKey, CreatedAt = DateTime.UtcNow,
                DetailJson = JsonSerializer.Serialize(new { result.Ok, result.Added, result.Updated, result.Removed, result.Error }),
            });
            await db.SaveChangesAsync(ct);
            return Results.Ok(await CalendarHolidayAdmin.PageAsync(db, year ?? DateTime.UtcNow.Year, ct));
        });
        return app;
    }

    private static async Task<IResult> SetHiddenAsync(Guid id, bool hidden, HttpContext http, IPopDbContext db, CancellationToken ct)
    {
        var h = await db.CompanyHolidays.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (h is null) return Results.NotFound();
        if (h.IsHidden != hidden)
        {
            h.IsHidden = hidden;
            Audit(db, http.User.FindFirst("nik")?.Value, hidden ? "calendar.holiday.hide" : "calendar.holiday.show", h,
                new { date = h.Date.ToString("yyyy-MM-dd"), h.Title, h.Source });
            await db.SaveChangesAsync(ct);
        }
        return Results.Ok(await CalendarHolidayAdmin.PageAsync(db, h.Date.Year, ct));
    }

    private static void Audit(IPopDbContext db, string? nik, string action, CompanyHoliday h, object detail) =>
        db.AuditLogs.Add(new AuditLog
        {
            ActorNik = nik, Action = action, Entity = "CompanyHoliday", EntityId = h.Id.ToString(),
            DetailJson = JsonSerializer.Serialize(detail), CreatedAt = DateTime.UtcNow,
        });

    /// The holidays of a year that apply to someone of <paramref name="siteId"/> (hidden ones never).
    public static async Task<List<HolidayDto>> ListAsync(IPopDbContext db, int year, Guid? siteId, CancellationToken ct)
    {
        var from = new DateTime(SafeYear(year), 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return await HolidayQueries.VisibleTo(db, siteId).Where(h => h.Date >= from && h.Date < from.AddYears(1))
            .OrderBy(h => h.Date).ThenBy(h => h.Title).Select(h => new HolidayDto(h.Id, h.Date, h.Title, h.Kind)).ToListAsync(ct);
    }
}
