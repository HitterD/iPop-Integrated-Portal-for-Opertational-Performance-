namespace IPop.Web.Services;

/// The "Schedule send" presets of the New Message window. The time is worked out when a preset is PICKED (not when the menu
/// was drawn), so "Later today 16:00" can never be scheduled in the past by a menu that stayed open or a clock that moved on.
public static class MailSchedulePresets
{
    public const int LaterToday = 0, TomorrowMorning = 1, TomorrowAfternoon = 2;

    /// "Later today" is offered only while 16:00 is still more than an hour away.
    public static bool LaterTodayOffered(DateTime now) => now.TimeOfDay < TimeSpan.FromHours(15);

    /// Local send time of a preset, or null when it is no longer in the future (the caller tells the person and sends nothing).
    public static DateTime? Target(int preset, DateTime now)
    {
        var t = preset switch
        {
            LaterToday => now.Date.AddHours(16),
            TomorrowMorning => now.Date.AddDays(1).AddHours(8),
            _ => now.Date.AddDays(1).AddHours(13),
        };
        return IsInFuture(t, now) ? t : null;
    }

    /// A scheduled time must still be ahead (a minute of slack: the worker picks mail up on its own tick).
    public static bool IsInFuture(DateTime local, DateTime now) => local > now.AddMinutes(1);
}
