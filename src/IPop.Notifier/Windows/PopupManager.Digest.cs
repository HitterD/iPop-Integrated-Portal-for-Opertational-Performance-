using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// The summary pop-up (08:00 / 13:00). Not a row in the Inbox: it stands for the quiet ones that are already there.
public sealed partial class PopupManager
{
    /// Not while pop-ups are paused, during Busy or Do Not Disturb, or without a free place for the card. It never joins
    /// the waiting cards: until it can show, it waits as the one <see cref="PendingDigest"/>.
    public bool CanShowDigest()
    {
        var s = settings.Effective(DateTime.UtcNow);
        return s.Popups == "on" && !BusyNow(s) && StackHasRoom();
    }

    /// Only after <see cref="CanShowDigest"/>.
    public void ShowDigest(Notice n)
    {
        var s = settings.Effective(DateTime.UtcNow);
        ShowWindow(n, s with { Style = PopupPolicy.StyleFor(n.EventType, s.Style) }, held: false);
    }
}
