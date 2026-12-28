using System.Text.RegularExpressions;

namespace IPop.Notifier.Core;

/// The Inbox's thread rule in C# (twin of Ui/inbox-model.js threadKey + needsAction), so the tray tooltip and taskbar
/// badge count Needs action the way the Inbox shows it: one per conversation (chat room, ticket, project task), and
/// only while it is unread. Pure, no Windows parts (compiled into IPop.Tests).
public static partial class InboxThreads
{
    /// "chat:{room}", "ticket:{id}", "task:{id}", or null when the notification stands alone.
    public static string? ThreadKey(string? targetUrl)
    {
        var u = targetUrl ?? "";
        if (ChatUrl().Match(u) is { Success: true } c) return "chat:" + c.Groups[1].Value.ToLowerInvariant();
        if (TicketUrl().Match(u) is { Success: true } t) return "ticket:" + t.Groups[1].Value.ToLowerInvariant();
        if (TaskUrl().Match(u) is { Success: true } k) return "task:" + k.Groups[1].Value.ToLowerInvariant();
        return null;
    }

    /// Needs action threads among unread notifications: a thread counts once when any of its unread updates is
    /// in the act tier or has something owed. The server's targetKey groups like the Inbox; else the link does.
    public static int CountNeedsAction(IEnumerable<(Guid Id, string? TargetKey, string? TargetUrl, bool Act)> unread) =>
        unread.Where(n => n.Act).Select(n => n.TargetKey ?? ThreadKey(n.TargetUrl) ?? "n:" + n.Id).Distinct().Count();

    /// What the server writes over a deleted message or task (NotificationCleanup): nothing is owed for those.
    public const string DeletedMessage = "Message deleted", DeletedTask = "Task deleted";

    /// The server's Needs action is still open (contract §2, NotificationViews.NeedsOpen): not done by the action
    /// itself, not expired, and the thing it is about was not deleted.
    public static bool Owes(string? needs, DateTime? resolvedAt, DateTime? until, string? body, DateTime now) =>
        needs is not null && resolvedAt is null && (until is null || until.Value.ToUniversalTime() > now)
        && body is not (DeletedMessage or DeletedTask);

    /// Does an unread row count as Needs action on the tray and taskbar? With a stage-3 server (it has a targetKey) a
    /// chat counts only when something is owed (a mention) or it is an emergency, as in the Inbox.
    public static bool CountsAsAction(string? targetKey, string? eventType, bool actTier, bool owes) =>
        owes || (actTier && (targetKey is null || eventType?.StartsWith("chat.") != true || eventType == "chat.emergency"));

    [GeneratedRegex("^/chat/([0-9a-fA-F-]{36})")]
    private static partial Regex ChatUrl();
    [GeneratedRegex("^/(?:idesk/)?tickets/([0-9a-fA-F-]{36})")]
    private static partial Regex TicketUrl();
    [GeneratedRegex(@"^/projects/[0-9a-fA-F-]{36}\?(?:.*&)?task=([0-9a-fA-F-]{36})")]
    private static partial Regex TaskUrl();
}
