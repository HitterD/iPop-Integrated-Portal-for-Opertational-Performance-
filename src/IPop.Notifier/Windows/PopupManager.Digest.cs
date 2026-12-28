using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// The summary pop-up (08:00 / 13:00). Not a row in the Inbox: it stands for the quiet ones that are already there.
public sealed partial class PopupManager
{
    /// Paused pop-ups: not shown at all (everything it counts is in the Inbox). Busy or Do Not Disturb: like any
    /// held pop-up it comes out when the person is back.
    public void ShowDigest(Notice n)
    {
        var s = settings.Effective(DateTime.UtcNow);
        if (s.Popups != "on") { Log.Info("popup", "summary skipped: pop-ups paused"); return; }
        var held = Held(n, s);
        if (held) Hold(n);
        ShowWindow(n, s with { Style = PopupPolicy.StyleFor(n.EventType, s.Style) }, held);
        state.Save();
    }
}
