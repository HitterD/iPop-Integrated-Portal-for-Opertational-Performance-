using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Calendar.Holidays;

/// Who sees which holiday: a hidden one nobody; one limited to a site only that site's people; the rest everyone.
/// Shared by the calendar feed, GET /api/calendar/holidays and Find a time so they never disagree.
public static class HolidayQueries
{
    public const string National = "national";
    public const string Cuti = "cuti";
    public const string Company = "company";

    public static IQueryable<CompanyHoliday> VisibleTo(IPopDbContext db, Guid? siteId) =>
        db.CompanyHolidays.AsNoTracking().Where(h => !h.IsHidden && (h.SiteId == null || h.SiteId == siteId));

    public static Task<Guid?> SiteOfAsync(IPopDbContext db, Guid userId, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SiteId).FirstOrDefaultAsync(ct);

    /// The words under a holiday: "National holiday" | "Cuti bersama" | "Company holiday".
    public static string Label(string kind) => kind switch
    {
        Company => "Company holiday",
        Cuti => "Cuti bersama",
        _ => "National holiday",
    };

    /// The feed item kind the Calendar styles by: "holiday" | "cuti-holiday" | "company-holiday".
    public static string FeedKind(string kind) => kind switch
    {
        Company => "company-holiday",
        Cuti => "cuti-holiday",
        _ => "holiday",
    };

    /// Find a time skips national and company days off, never cuti bersama (some plants work through it).
    public static bool BlocksMeetings(string kind) => kind != Cuti;
}
