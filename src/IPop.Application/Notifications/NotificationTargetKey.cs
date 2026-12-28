namespace IPop.Application.Notifications;

/// Which thing a notification is about ("ticket:{id}", "task:{id}"…), read from its link: notifications with the same key are
/// shown as one row. Null = nothing to group by. This is not how notifications are found for removal: that stays with
/// TargetNotifications and NotificationCleanup.
public static class NotificationTargetKey
{
    public const int MaxLength = 64;

    public static string? Of(string? targetUrl)
    {
        if (string.IsNullOrEmpty(targetUrl) || targetUrl[0] != '/') return null;
        var parts = targetUrl.Split('#', 2)[0].Split('?', 2);
        var path = parts[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var query = parts.Length > 1 ? parts[1] : "";
        var second = path.Length > 1 ? path[1] : null;
        return (path.Length > 0 ? path[0].ToLowerInvariant() : "") switch
        {
            "tickets" => Key("ticket", second),
            "idesk" when second == "tickets" && path.Length > 2 => IdeskKey(path[2]),
            "projects" => Key("task", Query(query, "task")) ?? Key("project", second),
            "hub" => Key("hub", second),
            "chat" => Key("chat", second),
            "mail" => Key("mail", Query(query, "mailId")),
            "news" => Key("news", second ?? Query(query, "post")),
            "notes" => Key("note", second),
            "calls" => Key("meeting", Query(query, "meeting")),
            "calendar" => Key("event", Query(query, "event")),
            _ => null,
        };
    }

    public static string For(string kind, Guid id) => $"{kind}:{id:D}";

    private static string? Key(string kind, string? id) => Guid.TryParse(id, out var g) ? For(kind, g) : null;

    /// iDesk's own ticket id: a Guid today, but iDesk decides (TicketService.NormalizeId keeps any other form too).
    private static string? IdeskKey(string id) => Key("idesk", id)
        ?? (id.Length <= MaxLength - "idesk:".Length && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? "idesk:" + id : null);

    private static string? Query(string query, string name) =>
        query.Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && p[0].Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[1]).FirstOrDefault();
}
