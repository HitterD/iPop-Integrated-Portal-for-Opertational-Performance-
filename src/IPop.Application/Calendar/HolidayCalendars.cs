using System.Text.RegularExpressions;

namespace IPop.Application.Calendar;

/// Tells a public-holiday calendar of a connected account (Google "Holidays in Indonesia", "Hari libur di Indonesia", the
/// "...#holiday@group.v.calendar.google.com" id) from an ordinary one. Shared by the sync/feed (red labels in the grid) and the
/// Settings "two holiday calendars are on" warning, so both agree on what a holiday calendar is. No database column is involved.
public static partial class HolidayCalendars
{
    [GeneratedRegex(@"^\s*(holidays?\s+(in|di)\b|public\s+holidays?\b|hari\s+libur\b|libur\s+nasional\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    public static bool IsHoliday(string? id, string? name) =>
        (id is not null && id.Contains("#holiday@", StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(name) && NamePattern().IsMatch(name));

    /// Same-day holidays collapse to one label: identical titles (trimmed, any case) count once.
    public static string TitleKey(string? title) => (title ?? "").Trim().ToLowerInvariant();
}
