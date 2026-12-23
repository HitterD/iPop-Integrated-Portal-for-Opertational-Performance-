namespace IPop.Application.Notifications;

/// "12 notifications while pop-ups were quiet": how many and where, never what they say. Hub event "notificationDigest"; an
/// older app ignores it. <paramref name="ByCategory"/>: NotificationCategory → count, only categories that have any.
public sealed record NotificationDigest(DateTime At, int Total, IReadOnlyDictionary<string, int> ByCategory)
{
    public string Title => Total == 1 ? "1 notification while pop-ups were quiet" : $"{Total} notifications while pop-ups were quiet";

    /// "Mail 5 · Chat 4 · iDesk 3", most first.
    public string Body => string.Join(" · ", ByCategory.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{LabelOf(c.Key)} {c.Value}"));

    private static string LabelOf(string category) => category switch
    {
        NotificationCategory.Mention => "Mentions",
        NotificationCategory.Chat => "Chat",
        NotificationCategory.Mail => "Mail",
        NotificationCategory.Tickets => "iDesk",
        NotificationCategory.Task => "Projects",
        NotificationCategory.Meeting => "Calendar",
        NotificationCategory.News => "News & Memos",
        _ => "iPop",
    };
}

/// 08:00 and 13:00 on the person's own clock, Monday to Friday. Public holidays are not looked at (owner, 2026-12-23).
public static class DigestSlots
{
    private static readonly int[] Hours = [8, 13];

    /// A summary that could not go out on the hour (Busy, quiet hours, the server was restarting) still may this long;
    /// after that it is part of the next one.
    public static readonly TimeSpan Late = TimeSpan.FromHours(1);

    /// Start (UTC) of the slot that is open now, or null.
    public static DateTime? Open(DateTime utcNow, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone);
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return null;
        foreach (var hour in Hours)
        {
            var start = local.Date.AddHours(hour);
            if (local >= start && local < start + Late) return utcNow - (local - start);
        }
        return null;
    }
}
