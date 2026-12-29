namespace IPop.Application.Notifications;

/// What an official mail tag does for one person. A notification without tags behaves as it always did.
public static class NotificationEffects
{
    /// Priority as clients get it. Never "high" for a tagged mail, whatever its High flag says: "high" makes an older Notifier
    /// break through Windows Focus. A newer one reads the level.
    public static string PriorityOf(string priority, short tagMask, string? level) =>
        tagMask == 0 ? priority
        : level == NotificationTags.NameOf(NotificationTag.Info) ? "low"
        : level is null && priority == "low" ? "low"   // URGENT the reader does not take as urgent, on a mass mail
        : "normal";

    /// "long" | "normal" | "none"; null = the app decides, as before.
    public static string? SoundOf(short tagMask, string? level) => tagMask == 0 ? null : level switch
    {
        "urgent" => "long",
        "sign" => "normal",
        "kpi" or "info" => "none",
        _ => null,
    };

    /// Pop-ups that Important only lets through whoever sent it. Mail and direct chat from a leader or VIP are added by
    /// the caller (NotificationQuiet); calls ring on their own path.
    public static bool IsImportant(string? eventType, string? targetUrl, string? level) =>
        level is "urgent" or "sign"
        || NotificationCategory.Of(eventType, targetUrl) == NotificationCategory.Mention
        || (eventType ?? "").Trim().ToLowerInvariant() is "chat.emergency" or "meeting.invited" or "meeting.reminder" or "calendar.reminder" or "hub.ask" or "hub.remind" or KeptEditNotice.EventType;
}

/// Hide content: a pop-up says who or which app, not what. The sender's name is the title of mail and chat already; every
/// other title (a ticket, a meeting) is content too. Emergencies always show in full.
public static class NotificationHiddenText
{
    public static (string Title, string Body) Of(string? eventType, string? targetUrl, string title, string body)
    {
        var e = (eventType ?? "").Trim().ToLowerInvariant();
        if (e == "chat.emergency") return (title, body);
        if (e.StartsWith("hub.")) return ("The Hub", "New update");
        if (e.StartsWith("note.")) return ("Notes", "New update");
        return NotificationCategory.Of(eventType, targetUrl) switch
        {
            NotificationCategory.Mail => (title, "New email"),
            NotificationCategory.Chat => (title, "New message"),
            NotificationCategory.Mention when e.StartsWith("chat.") => (title, "New message"),
            NotificationCategory.Tickets => ("iDesk", "New update"),
            NotificationCategory.Task or NotificationCategory.Mention => ("Projects", "New update"),
            NotificationCategory.Meeting => ("Calendar", "New update"),
            NotificationCategory.News => ("News & Memos", "New update"),
            _ => ("iPop", "New update"),
        };
    }
}

/// Section "Notifications". Both are off until the owner approves the list of names, and until the Notifier's catch-up
/// respects Hide content (stage 3).
public sealed record NotificationOptions(bool ImportantOnlyAuto = false, bool HideContentAllModules = false)
{
    public static readonly NotificationOptions Default = new();
}
