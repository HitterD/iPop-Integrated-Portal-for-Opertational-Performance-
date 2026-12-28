using IPop.Infrastructure.Calendar.Holidays;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// What Admin → Holidays shows: every holiday of the year (hidden ones too), the Google sync status and the sites to pick from.
public static class CalendarHolidayAdmin
{
    /// Source "manual" | "google"; AddedBy the admin who typed a manual one; SiteName when it is limited to one site.
    public record AdminHolidayDto(Guid Id, DateTime Date, string Title, string Kind, string Source, bool IsHidden, Guid? SiteId, string? SiteName, string? AddedBy);
    public record SiteOption(Guid Id, string Name);
    public record AdminHolidayPage(int Year, List<AdminHolidayDto> Holidays, HolidaySyncStatus Sync, List<SiteOption> Sites);

    public static async Task<AdminHolidayPage> PageAsync(IPopDbContext db, int year, CancellationToken ct)
    {
        year = CalendarHolidayEndpoints.SafeYear(year); // never a DateTime out of range
        var from = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddYears(1);
        var rows = await db.CompanyHolidays.AsNoTracking().Where(h => h.Date >= from && h.Date < to)
            .OrderBy(h => h.Date).ThenBy(h => h.Title)
            .Select(h => new AdminHolidayDto(h.Id, h.Date, h.Title, h.Kind, h.Source, h.IsHidden, h.SiteId,
                db.Sites.Where(s => s.Id == h.SiteId).Select(s => s.Name).FirstOrDefault(),
                db.Users.Where(u => u.Id == h.CreatedById).Select(u => u.Name).FirstOrDefault()))
            .ToListAsync(ct);
        var sites = await db.Sites.AsNoTracking().Where(s => s.IsActive).OrderBy(s => s.Name).Select(s => new SiteOption(s.Id, s.Name)).ToListAsync(ct);
        return new AdminHolidayPage(year, rows, await HolidaySyncService.StatusAsync(db, ct), sites);
    }
}
