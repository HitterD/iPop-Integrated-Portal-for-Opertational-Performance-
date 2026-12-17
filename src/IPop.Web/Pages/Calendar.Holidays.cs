// Calendar page — holidays as a red label on the date (Month) or a slim strip under the day header (Week, Day), settings v2 §6.
// They leave the chip lists, so a holiday never takes one of the Month "cap" slots, and the same holiday never shows twice.
using IPop.Application.Calendar;

namespace IPop.Web.Pages;

public partial class Calendar
{
    /// Everything on a day except the holidays: the chips (Month) and all-day / timed items (Week, Day).
    internal IEnumerable<FeedItem> ItemsOnNoHolidays(DateTime day, bool withOthers = false, GridCol? col = null) =>
        ItemsOn(day, withOthers, col).Where(i => !i.IsHoliday);

    internal IEnumerable<FeedItem> AllDayOnNoHolidays(DateTime day, GridCol? col = null) =>
        AllDayOn(day, col).Where(i => !i.IsHoliday);

    /// The holiday labels of a day: one per title (any case, trimmed), and when more than one holiday source sends the day (iPop's own
    /// national/company holidays, "Holidays in Indonesia", "Hari libur di Indonesia"…) only one source's labels are kept: iPop's own
    /// first, else the first connected calendar by name.
    internal List<FeedItem> HolidaysOn(DateTime day, GridCol? col = null) => DistinctHolidays(ItemsOn(day, true, col).Where(i => i.IsHoliday));

    /// Settings › General › Show Indonesian holidays: the very setting of the rail's "Holidays" checkbox (hidden sources), on by default.
    internal async Task SetShowHolidaysAsync(bool show)
    {
        if (show == !hidden.Contains("holidays")) return;
        await ToggleSourceAsync("holidays");
    }

    /// Cuti bersama (iPop's own kind, or a connected holiday calendar's "Cuti Bersama …" title): a softer red, Find a time ignores it.
    internal static bool IsCuti(FeedItem i) => i.Kind == "cuti-holiday"
        || (i.Source != "holidays" && i.Title.Contains("cuti bersama", StringComparison.OrdinalIgnoreCase));

    /// "cuti" on the label of a cuti bersama, else nothing.
    internal static string HolidayClass(FeedItem i) => IsCuti(i) ? "cuti" : "";

    /// "National holiday" | "Cuti bersama" | "Company holiday".
    internal static string HolidayKindLabel(FeedItem i) => i.Kind == "company-holiday" ? "Company holiday" : IsCuti(i) ? "Cuti bersama" : "National holiday";

    internal static List<FeedItem> DistinctHolidays(IEnumerable<FeedItem> holidays)
    {
        var list = holidays.ToList();
        // iPop's own holidays have no ExtKey (""), which sorts before every connected calendar's key.
        var sources = list.Select(i => i.ExtKey ?? "").Distinct().Order(StringComparer.Ordinal).ToList();
        if (sources.Count > 1) list = list.Where(i => (i.ExtKey ?? "") == sources[0]).ToList();
        return list.GroupBy(i => HolidayCalendars.TitleKey(i.Title)).Select(g => g.First()).ToList();
    }
}
