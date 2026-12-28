namespace IPop.Notifier.Core;

/// Which pop-ups still come while pop-ups are paused, or while Windows or iPop say "busy" (owner 2026-12-28, Q53; spec
/// stage 3: URGENT never breaks through a pause, Focus or Do Not Disturb; chat.emergency always shows). Pure, no
/// Windows parts (compiled into IPop.Tests). breakThrough = the setting "Let Needs action break through".
public static class PopupPolicy
{
    public static bool Emergency(string? eventType) => eventType == "chat.emergency";

    /// Pop-ups paused or off. A leader's or VIP's mail waits too.
    public static bool BreaksPause(string? eventType, bool needsAction, bool breakThrough, bool urgentMail, bool mail, bool fromLeaderOrVip) =>
        Emergency(eventType) || (needsAction && breakThrough && !urgentMail && !(mail && fromLeaderOrVip));

    /// Full screen, Windows Focus / Do Not Disturb, iPop status Busy.
    public static bool BreaksBusy(string? eventType, bool needsAction, bool breakThrough, bool urgentMail) =>
        Emergency(eventType) || (needsAction && breakThrough && !urgentMail);

    /// Stopped by a pause and not to pop up later either: it goes straight to the Inbox (marked "Missed").
    public static bool StraightToInbox(bool urgentMail, bool mail, bool fromLeaderOrVip) => urgentMail || (mail && fromLeaderOrVip);
}
