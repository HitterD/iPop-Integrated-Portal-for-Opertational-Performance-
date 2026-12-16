using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPop.Web.Components.Calendar;

/// Calendar settings › Display (#109 K4): how the calendar opens and how the day grid looks.
/// Stored per user in the same user-settings store as the view and hidden sources (no database column).
public sealed record CalendarDisplay(
    string? DefaultView = null, bool WeekStartsSunday = false,
    int WorkStartMin = 8 * 60, int WorkEndMin = 17 * 60, bool ShowWeekends = true, bool Hour24 = true)
{
    public const string Key = "ipop.calendar.display";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly CalendarDisplay Default = new();

    /// null = the user never changed a Display setting (the page keeps the last-used view then).
    public static CalendarDisplay? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<CalendarDisplay>(json, Json)?.Sanitized(); }
        catch (JsonException) { return null; }
    }

    public string ToJson() => JsonSerializer.Serialize(Sanitized(), Json);

    /// Working hours snap to 30 minutes and always leave at least an hour; an unknown default view is dropped.
    public CalendarDisplay Sanitized()
    {
        var start = Math.Clamp(WorkStartMin / 30 * 30, 0, 23 * 60);
        var end = Math.Clamp(WorkEndMin / 30 * 30, start + 60, 24 * 60);
        var view = DefaultView is "day" or "week" or "month" or "agenda" ? DefaultView : null; // null = keep the last-used view
        return this with { DefaultView = view, WorkStartMin = start, WorkEndMin = end };
    }

    [JsonIgnore] public DayOfWeek FirstDay => WeekStartsSunday ? DayOfWeek.Sunday : DayOfWeek.Monday;

    public DateTime StartOfWeek(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek - (int)FirstDay + 7) % 7));

    /// Mon..Sun, or Sun..Sat when the week starts on Sunday.
    [JsonIgnore] public string[] WeekdayShort => WeekStartsSunday
        ? ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"]
        : ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

    /// 24-hour "09:30" or 12-hour "9:30 AM", for chips, the grid and Agenda.
    public string Time(DateTime t) => Hour24
        ? t.ToString("HH:mm", CultureInfo.InvariantCulture)
        : t.ToString("h:mm", CultureInfo.InvariantCulture) + (t.Hour < 12 ? " AM" : " PM");

    /// Gutter label of a whole hour (the 00:00 row stays empty so the first label is not cut off).
    public string HourLabel(int hour) => hour == 0 ? "" : Hour24 ? $"{hour:00}:00" : $"{(hour % 12 == 0 ? 12 : hour % 12)} {(hour < 12 ? "AM" : "PM")}";

    public static string MinutesLabel(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";

    /// A time input reports "07:00" or, with a step, "07:00:00"; anything else keeps the fallback.
    public static int ParseMinutes(string? time, int fallback) =>
        TimeOnly.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t.Hour * 60 + t.Minute : fallback;
}
