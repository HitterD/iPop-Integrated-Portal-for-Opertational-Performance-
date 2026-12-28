namespace IPop.Notifier.Core;

public enum Fate { Show, Wait, ToInbox }

/// Which pop-ups still come while pop-ups are paused, or while Windows or iPop say "busy" (owner 2026-12-28, Q53; spec
/// stage 3: URGENT never breaks through a pause, Focus or Do Not Disturb; chat.emergency always shows). Pure, no
/// Windows parts (compiled into IPop.Tests). breakThrough = the setting "Let Needs action break through".
public static class PopupPolicy
{
    public static bool Emergency(string? eventType) => eventType == "chat.emergency";

    /// The summary is always a small card as tall as its few lines (mockup "Toast rangkuman"), whatever the popup style.
    public static string StyleFor(string? eventType, string style) => eventType == "system.digest" ? "stack" : style;

    /// Pop-ups paused or off. A leader's or VIP's mail waits too.
    public static bool BreaksPause(string? eventType, bool needsAction, bool breakThrough, bool urgentMail, bool mail, bool fromLeaderOrVip) =>
        Emergency(eventType) || (needsAction && breakThrough && !urgentMail && !(mail && fromLeaderOrVip));

    /// Full screen, Windows Focus / Do Not Disturb, iPop status Busy.
    public static bool BreaksBusy(string? eventType, bool needsAction, bool breakThrough, bool urgentMail) =>
        Emergency(eventType) || (needsAction && breakThrough && !urgentMail);

    /// Stopped by a pause and not to pop up later either: it goes straight to the Inbox (marked "Missed").
    public static bool StraightToInbox(bool urgentMail, bool mail, bool fromLeaderOrVip) => urgentMail || (mail && fromLeaderOrVip);

    /// May a waiting pop-up come out now? Not while pop-ups are paused (unless it breaks through a pause), and not while
    /// it is held for a busy screen.
    public static bool MayShow(bool paused, bool breaksPause, bool held) => (!paused || breaksPause) && !held;

    /// What happens to one that waits in a queue: it opens, keeps waiting, or leaves for the Inbox.
    public static Fate FateOf(bool paused, bool breaksPause, bool straightToInbox, bool held) =>
        paused && !breaksPause && straightToInbox ? Fate.ToInbox : MayShow(paused, breaksPause, held) ? Fate.Show : Fate.Wait;

    /// Which waiting one opens next. One that has to wait never blocks the ones behind it: the first that may show is
    /// taken (an emergency before the others), and the rest keep their order. Gone = what leaves without a pop-up.
    public static (T? Next, List<T> ToInbox, List<T> Left) Pick<T>(IEnumerable<T> queue, Func<T, Fate> fate, Func<T, bool> emergency) where T : class
    {
        var all = queue.Select(x => (Item: x, Fate: fate(x))).ToList();
        var show = all.Where(x => x.Fate == Fate.Show).Select(x => x.Item).ToList();
        var next = show.FirstOrDefault(emergency) ?? show.FirstOrDefault();
        return (next, all.Where(x => x.Fate == Fate.ToInbox).Select(x => x.Item).ToList(),
            all.Where(x => x.Fate != Fate.ToInbox && !ReferenceEquals(x.Item, next)).Select(x => x.Item).ToList());
    }
}
