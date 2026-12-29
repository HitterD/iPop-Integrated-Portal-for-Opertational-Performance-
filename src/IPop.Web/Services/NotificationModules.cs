using IPop.Application.Notifications;

namespace IPop.Web.Services;

/// Shared UI definition for the 8 notification preference categories so Notifications Preferences,
/// NotificationSettingsDialog, and Phone settings never drift out of sync.
public sealed record NotificationCategoryInfo(string Id, string Label, string Icon, string Description);

public static class NotificationCategories
{
    public static readonly IReadOnlyList<NotificationCategoryInfo> All =
    [
        new(NotificationCategory.Mention, "Mentions", "at-sign", "Direct mentions in chat and notes"),
        new(NotificationCategory.Chat, "Chat", "message-circle", "Direct and group messages"),
        new(NotificationCategory.Mail, "Mail", "mail", "Incoming emails and deliveries"),
        new(NotificationCategory.Tickets, "iDesk", "life-buoy", "Support ticket updates and replies"),
        new(NotificationCategory.Task, "Tasks", "kanban", "Assignments and deadlines"),
        new(NotificationCategory.Meeting, "Meetings & Calls", "calendar", "Incoming, missed calls and meetings"),
        new(NotificationCategory.News, "Memos & News", "newspaper", "Announcements and required-reading memos"),
        new(NotificationCategory.System, "System", "shield-check", "Updates and maintenance"),
    ];

    /// Parses comma-separated MutedTypes, normalizing legacy aliases ("call" -> "meeting", "project" -> "task")
    /// to match NotificationCategory.IsMuted.
    public static HashSet<string> ParseMuted(string? mutedTypes)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(mutedTypes)) return set;
        foreach (var raw in mutedTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Equals("call", StringComparison.OrdinalIgnoreCase)) set.Add(NotificationCategory.Meeting);
            else if (raw.Equals("project", StringComparison.OrdinalIgnoreCase)) set.Add(NotificationCategory.Task);
            else set.Add(raw);
        }
        return set;
    }
}

/// Which iPop module a notification belongs to, so banners and the bell tray can wear that
/// module's colour, icon and name. The shell item only carries the coarse type
/// (chat/mail/news/project/system), so the target link refines it: meetings, calendar, notes,
/// files and admin all arrive as "system" but deep-link into their own page.
public sealed record NotificationModule(string Key, string Label, string Icon);

public static class NotificationModules
{
    public static readonly NotificationModule Chat = new("chat", "Chat", "message-circle");
    public static readonly NotificationModule Mention = new("mention", "Mention", "at-sign");
    public static readonly NotificationModule Mail = new("mail", "Mail", "mail");
    public static readonly NotificationModule Meeting = new("meeting", "Meetings", "video");
    public static readonly NotificationModule Calendar = new("calendar", "Calendar", "calendar-days");
    public static readonly NotificationModule News = new("news", "News & Memos", "newspaper");
    public static readonly NotificationModule Memo = new("memo", "Required-reading memos", "megaphone");
    public static readonly NotificationModule Project = new("project", "Projects", "kanban");
    public static readonly NotificationModule Notes = new("notes", "Notes", "notebook-pen");
    public static readonly NotificationModule Files = new("files", "Files", "folder");
    public static readonly NotificationModule Tickets = new("tickets", "Tickets", "life-buoy");
    public static readonly NotificationModule Hub = new("hub", "The Hub", "messages-square");
    public static readonly NotificationModule Admin = new("admin", "Administration", "shield-check");
    public static readonly NotificationModule System = new("system", "System", "bell");
    public static readonly NotificationModule Summary = new("system", "Summary", "bell");

    public static NotificationModule For(ShellNotificationItem item) => For(item.Type, item.Title, item.TargetUrl);

    public static NotificationModule For(string? type, string? title, string? targetUrl)
    {
        var e = (type ?? "").ToLowerInvariant();
        var t = (title ?? "").ToLowerInvariant();
        var path = (targetUrl ?? "").Split('?', '#')[0].ToLowerInvariant();

        if (e == "digest") return Summary;
        if (e.Contains("mention") || t.Contains("menyebut") || t.Contains("mentioned"))
            return path.StartsWith("/notes") ? Notes : Mention;
        if (path.StartsWith("/notes")) return Notes;
        if (path.StartsWith("/tickets") || e.StartsWith("ticket")) return Tickets;
        if (path.StartsWith("/hub") || e.StartsWith("hub.")) return Hub;
        if (path.StartsWith("/calls") || path.StartsWith("/meeting")) return Meeting;
        if (path.StartsWith("/calendar")) return Calendar;
        if (path.StartsWith("/files") || KeptEditNotice.IdOf(targetUrl) is not null) return Files;
        if (path.StartsWith("/admin")) return Admin;

        if (e.StartsWith("chat")) return Chat;
        return e switch
        {
            "mail" => Mail,
            "project" => Project,
            "news" when t.Contains("required reading") || t.Contains("wajib baca") || t.Contains("memo") => Memo,
            "news" => News,
            _ when path.StartsWith("/chat") => Chat,
            _ when path.StartsWith("/mail") => Mail,
            _ when path.StartsWith("/projects") => Project,
            _ when path.StartsWith("/news") => News,
            _ when t.Contains("meeting") || t.Contains("rapat") => Meeting,
            _ => System,
        };
    }
}

/// One-line preview of a notification body for lists (bell, banner, inbox rows), which clamp to two lines and
/// would otherwise run every line together. iDesk ticket bodies are "Person · Role · Unit\nwhat happened\n#number":
/// the preview leads with what happened, then who ("Marked as resolved… · Rizky Ardiansyah"); the detail view
/// still shows every line.
public static class NotificationPreview
{
    public static string Of(string? body, string? targetUrl)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var url = targetUrl ?? "";
        if (!url.StartsWith("/tickets/", StringComparison.Ordinal) && !url.StartsWith("/idesk/tickets/", StringComparison.Ordinal)) return body;
        var lines = body.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (lines.Count > 1 && lines[^1].StartsWith('#')) lines.RemoveAt(lines.Count - 1);
        if (lines.Count < 2) return lines.FirstOrDefault() ?? "";
        var person = lines[0].Split(" · ")[0];
        var sentence = string.Join(" ", lines.Skip(1));
        // A chat line already names the sender ("Rizky: “…”").
        return sentence.Contains(": “", StringComparison.Ordinal) ? sentence : $"{sentence} · {person}";
    }
}
