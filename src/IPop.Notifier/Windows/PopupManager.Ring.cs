using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// The meeting ring card stands in for that meeting's invitation while it shows (NotifierApp.Ring.cs).
public sealed partial class PopupManager
{
    /// True = the ring card covers this notification: not shown now.
    public Func<Notice, bool>? Absorb { get; set; }

    /// Meeting invitations shown as a toast, to take down when their ring arrives just after.
    private readonly List<Notice> recentToasts = [];
    private void RememberInvite(Notice n)
    {
        if (n.EventType != "meeting.invited") return;
        recentToasts.Add(n);
        if (recentToasts.Count > 20) recentToasts.RemoveAt(0);
    }

    /// Takes down an invitation that came before its ring (window, waiting card, pending one, toast) and returns it. A
    /// window the person opened themselves or is using stays.
    public List<Notice> TakeInvites(Func<Notice, bool> invite)
    {
        var taken = new List<Notice>();
        var queued = waiting.ToList();
        waiting.Clear();
        foreach (var n in queued) if (invite(n)) taken.Add(n); else waiting.Enqueue(n);
        var pending = backlog.ToList();
        backlog.Clear();
        foreach (var n in pending)
            if (invite(n)) { taken.Add(n); state.Shown.Add(n.Id); backlogTotal--; }
            else backlog.Enqueue(n);
        foreach (var w in open.Where(w => !w.IsDisposed && !w.Manual && !w.Writing && !w.Acted && invite(w.Notice)).ToList())
        {
            taken.Add(w.Notice);
            w.Close();
        }
        foreach (var n in recentToasts.Where(invite).ToList())
        {
            foreach (var t in state.Toasts.Where(t => t.Ids is [var only] && only == n.Id).ToList())
            {
                Toasts.Remove(t.Tag, t.Group);
                state.Toasts.Remove(t);
                taken.Add(n);
            }
            recentToasts.Remove(n);
        }
        return taken.DistinctBy(n => n.Id).ToList();
    }

    /// The ring was missed: the invitation shows as it would have.
    public void Restore(Notice n)
    {
        state.Shown.Remove(n.Id);
        state.Held.Remove(n.Id);
        Show(n);
    }
}
