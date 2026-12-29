namespace IPop.Application.Notifications;

/// What the event type alone says about a notification. The level of anything but mail is only for the tag filter and
/// Important only: it never changes a toast, a sound or the badge.
public static class NotificationRules
{
    public static readonly TimeSpan MentionFor = TimeSpan.FromDays(7), MissedCallFor = TimeSpan.FromDays(2);   // as on the Dashboard

    public static string? LevelOf(string? eventType)
    {
        var e = Clean(eventType);
        if (e == "chat.emergency") return NotificationTags.NameOf(NotificationTag.Urgent);
        if (e is "memo.mandatory" or "memo.reminder" or "approval.requested") return NotificationTags.NameOf(NotificationTag.Sign);
        if (e == KeptEditNotice.EventType) return null;   // the person's own work, not news
        return e == "memo.published" || e.StartsWith("news.") || e.StartsWith("system.") || e.StartsWith("files.")
            ? NotificationTags.NameOf(NotificationTag.Info) : null;
    }

    /// The action the event waits for, and until when (null = until it is done).
    public static (string? Needs, DateTime? Until) NeedsOf(string? eventType, string? targetUrl, DateTime now) => Clean(eventType) switch
    {
        "chat.mention" or "hub.mention" or "note.mention" or "project.task_mention" => (NotificationNeed.Reply, now + MentionFor),
        "hub.ask" or "ticket.message_created" => (NotificationNeed.Reply, null),
        // Only the requester confirms a resolved ticket; the technician's copy links to /idesk/tickets.
        "ticket.resolved" when targetUrl?.StartsWith("/tickets/", StringComparison.OrdinalIgnoreCase) == true => (NotificationNeed.Reply, null),
        "meeting.invited" => (NotificationNeed.Rsvp, null),
        "memo.mandatory" or "memo.reminder" => (NotificationNeed.Ack, null),
        "project.task_due_reminder" or "project.task_due_tomorrow" or "project.task_due_today" => (NotificationNeed.Task, null),
        "call.missed" => (NotificationNeed.Call, now + MissedCallFor),
        _ => (null, null),
    };

    private static string Clean(string? eventType) => (eventType ?? "").Trim().ToLowerInvariant();
}
