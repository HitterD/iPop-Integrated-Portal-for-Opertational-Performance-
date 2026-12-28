using IPop.Application.Notifications;
using IPop.Application.Notifier;

namespace IPop.Notifier.Core;

/// What the server's focus fields mean for pop-ups, toasts and sounds. The server decides (contract: quietReason, level,
/// tags, hideContent); a server that sends none of them changes nothing here. Pure, no Windows parts (compiled into
/// IPop.Tests).
public static class QuietRules
{
    /// No pop-up, toast or sound: the server gave a reason (info, muted, quiet_hours, busy, important_only, silent), or
    /// it is a mail tagged INFO. The notification stays in the Inbox.
    public static bool NoPopup(string? quietReason, string? level, IReadOnlyList<string>? tags) =>
        !string.IsNullOrEmpty(quietReason) || NotifierSettings.IsMailInfo(level, tags);

    /// Nor after the PC was off or offline: additionally mass mail, also from a leader or VIP.
    public static bool NoCatchUp(string? quietReason, string? level, IReadOnlyList<string>? tags, string? eventType, string? priority) =>
        NoPopup(quietReason, level, tags) || NotifierSettings.KindOf(eventType, priority) == "mailmass";

    /// What an automatic pop-up or toast may say. <paramref name="hide"/> = Hide content (the row's flag or the account's
    /// setting): who or which app, not what. An emergency always shows in full.
    public static (string Title, string Body, bool Hidden) Shown(string? eventType, string? targetUrl, string title, string body, bool hide)
    {
        if (!hide || eventType == "chat.emergency") return (title, body, false);
        var (t, b) = NotificationHiddenText.Of(eventType, targetUrl, title, body);
        return (t, b, true);
    }
}
