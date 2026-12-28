using IPop.Infrastructure.Calendar.External;

namespace IPop.Infrastructure.Calendar.Holidays;

/// One day of Google's "Hari libur di Indonesia" calendar. Date is a UTC-midnight date; Kind "national" | "cuti".
public sealed record FetchedHoliday(string Uid, DateTime Date, string Title, string Kind);

/// Reads Google's public holiday ICS with the shared <see cref="ICalendarReader"/> (no second VEVENT parser).
public static class HolidayIcs
{
    /// An event longer than this is not a holiday (a broken feed); only its first day is kept.
    private const int MaxDays = 14;

    /// True when the text is a whole iCalendar document: BEGIN:VCALENDAR and END:VCALENDAR (an HTML error page, an empty body or a
    /// download cut off half way is not).
    public static bool LooksLikeIcs(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)
        && text.Contains("END:VCALENDAR", StringComparison.OrdinalIgnoreCase);

    /// "cuti" when the title or description says Cuti Bersama (any case), else "national".
    public static string KindOf(string title, string? description) =>
        title.Contains("cuti bersama", StringComparison.OrdinalIgnoreCase)
        || (description?.Contains("cuti bersama", StringComparison.OrdinalIgnoreCase) ?? false) ? "cuti" : "national";

    /// Google marks days that are not days off ("Hari Ibu", "Hari Valentine") with the description "Perayaan" / "Observance".
    public static bool IsObservance(string? description) =>
        description is { } d && (d.TrimStart().StartsWith("Perayaan", StringComparison.OrdinalIgnoreCase)
            || d.TrimStart().StartsWith("Observance", StringComparison.OrdinalIgnoreCase));

    /// The holidays of the feed, one per day (a multi-day event becomes one row per day, uid "#yyyyMMdd" after the first),
    /// cancelled events and observances (never a cuti bersama) left out.
    public static List<FetchedHoliday> Parse(string ics)
    {
        var result = new List<FetchedHoliday>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ev in ICalendarReader.Read(ics, null))
        {
            if (ev.Skip) continue;
            var title = ev.Summary.Trim();
            if (title.Length == 0 || title == "(no title)") continue;
            if (title.Length > 120) title = title[..120];
            var kind = KindOf(title, ev.Description);
            if (kind != "cuti" && IsObservance(ev.Description)) continue;
            var first = DateTime.SpecifyKind(ev.StartUtc.Date, DateTimeKind.Utc);
            var days = ev.AllDay ? Math.Clamp((int)(ev.EndUtc.Date - first).TotalDays, 1, MaxDays) : 1;
            for (var i = 0; i < days; i++)
            {
                var uid = i == 0 ? ev.Uid : $"{ev.Uid}#{first.AddDays(i):yyyyMMdd}";
                if (uid.Length > 256) uid = uid[..256];
                if (seen.Add(uid)) result.Add(new FetchedHoliday(uid, first.AddDays(i), title, kind));
            }
        }
        return result;
    }
}
