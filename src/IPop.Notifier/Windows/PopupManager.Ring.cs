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

    /// Takes down a meeting's invitation (window, waiting card, pending one, toast) and returns what can be shown again:
    /// it came before its ring, or the meeting was answered somewhere else. It stays in the Inbox. A window the person
    /// opened themselves or is using stays.
    public List<Notice> TakeInvites(Guid meetingId)
    {
        bool Invite(Notice n) => MeetingRing.IsInviteOf(meetingId, n.EventType, n.TargetUrl, n.TargetKey);
        var taken = new List<Notice>();
        var queued = waiting.ToList();
        waiting.Clear();
        foreach (var n in queued) if (Invite(n)) taken.Add(n); else waiting.Enqueue(n);
        var pending = backlog.ToList();
        backlog.Clear();
        foreach (var n in pending)
            if (Invite(n)) { taken.Add(n); MarkShown(n); backlogTotal--; }
            else backlog.Enqueue(n);
        foreach (var w in open.Where(w => !w.IsDisposed && !w.Manual && !w.Writing && !w.Acted && Invite(w.Notice)).ToList())
        {
            taken.Add(w.Notice);
            w.Close();
        }
        foreach (var t in state.Toasts.Where(t => MeetingRing.IsInviteOf(meetingId, "meeting.invited", t.InviteUrl, null)).ToList())
        {
            Toasts.Remove(t.Tag, t.Group);
            state.Toasts.Remove(t);
            taken.AddRange(recentToasts.Where(n => t.Ids.Contains(n.Id)));
        }
        recentToasts.RemoveAll(Invite);
        state.Save();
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
