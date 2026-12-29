using System.Globalization;

namespace IPop.Web.Services;

/// Date headings in the mail list: Today · Yesterday · This week · Earlier in December · November · December 2025.
/// Scheduled mail lies ahead: Today · Tomorrow · December · January 2027. Local dates.
public static class MailDayGroup
{
    public static string Of(DateTime? at, DateTime today)
    {
        if (at is not { } t) return "Earlier";
        var day = t.Date;
        today = today.Date;
        if (day == today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        if (day == today.AddDays(1)) return "Tomorrow";
        if (day < today && day > today.AddDays(-7)) return "This week";
        var month = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(day.Month);
        if (day.Year != today.Year) return $"{month} {day.Year}";
        return day.Month == today.Month && day < today ? $"Earlier in {month}" : month;
    }
}
