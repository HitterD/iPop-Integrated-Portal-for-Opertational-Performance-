using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// What happened to a notification elsewhere (read, snoozed, Done, deleted) reaches its popup, its queued item and its
/// "+N other chats" row. Rules: <see cref="PopupSync"/>.
public sealed partial class PopupManager
{
    /// Live chat cards whose inbox row was seen unread (the row appears a moment after the card).
    private readonly HashSet<Notice> seenOpen = new(ReferenceEqualityComparer.Instance);

    private static SyncKey? KeyOf(Notice n) =>
        !n.Synthetic ? new(n.Id, null, n.At) : Toasts.RoomOf(n.TargetUrl) is { } room ? new(null, room, n.At) : null;

    private static bool IsEmergencyNotice(Notice n) => n.EventType == "chat.emergency";

    /// Everything on screen or waiting to be, for <see cref="PopupSync.ReadAsync"/>.
    public void SyncKeys(HashSet<SyncKey> keys, HashSet<SyncKey> deletedOnly, HashSet<SyncKey> tellDone)
    {
        foreach (var w in open.Where(w => !w.IsDisposed))
        {
            if (KeyOf(w.Notice) is not { } key) continue;
            keys.Add(key);
            if (w.Manual) deletedOnly.Add(key);
            else if (w.Acted || IsEmergencyNotice(w.Notice)) tellDone.Add(key);
        }
        foreach (var n in waiting.Concat(backlog).Concat(chats.Others).Concat(dueAgain.Select(d => d.Notice)))
        {
            if (KeyOf(n) is not { } key) continue;
            keys.Add(key);
            if (IsEmergencyNotice(n)) tellDone.Add(key);
        }
    }

    public void Sync(IReadOnlyDictionary<SyncKey, SyncAnswer> answers)
    {
        SyncAnswer Answer(Notice n)
        {
            var a = KeyOf(n) is { } key && answers.TryGetValue(key, out var found) ? found : default;
            // A snooze that is over by this PC's clock (it runs ahead of the server's) is due, not snoozed.
            return a is { State: ServerState.Snoozed, SnoozedUntil: { } end } && end <= DateTime.UtcNow ? new(ServerState.Open) : a;
        }
        bool Goes(Notice n, bool manual = false, bool busy = false, bool acted = false)
        {
            var state = Answer(n).State;
            if (state == ServerState.Open) seenOpen.Add(n);
            return PopupSync.Closes(state, manual, busy, acted, IsEmergencyNotice(n), n.Synthetic, seenOpen.Contains(n));
        }
        // Snoozed elsewhere: the server only hides it, so the app brings it back when the snooze ends.
        var later = new List<(Notice, DateTime)>();
        bool Drop(Notice n)
        {
            if (!Goes(n)) return false;
            if (Answer(n) is { State: ServerState.Snoozed, SnoozedUntil: { } until }) later.Add((n, until));
            return true;
        }

        // Already snoozed here: follow a new snooze time, forget it when it was dealt with meanwhile.
        foreach (var due in dueAgain.ToList())
        {
            var answer = Answer(due.Notice);
            if (answer is { State: ServerState.Snoozed, SnoozedUntil: { } until })
                dueAgain[dueAgain.IndexOf(due)] = (due.Notice, until);
            else if (Goes(due.Notice)) { dueAgain.Remove(due); snoozed.Remove(due.Notice.Id); }
        }

        // The queues first, so closing a window never brings up one that is gone too.
        var queued = waiting.ToList();
        waiting.Clear();
        foreach (var n in queued.Where(n => !Drop(n))) waiting.Enqueue(n);
        var pending = backlog.ToList();
        backlog.Clear();
        foreach (var n in pending)
        {
            if (!Drop(n)) { backlog.Enqueue(n); continue; }
            state.Shown.Add(n.Id);
            backlogTotal--;
        }
        var folded = chats.RemoveWhere(Drop);

        foreach (var w in open.Where(w => !w.IsDisposed).ToList())
        {
            if (!Goes(w.Notice, w.Manual, w.Replying || w.Writing, w.Acted)) continue;
            if (Answer(w.Notice) is { State: ServerState.Snoozed, SnoozedUntil: { } until }) later.Add((w.Notice, until));
            if (w == chatCard) chats.PromoteNext = true;
            w.Close();
        }
        foreach (var (n, until) in later) Schedule(n, until);

        if (folded && chatCard is { IsDisposed: false } c) c.SetOthers(chats.Others);
        NextBacklog();
        state.Save();
        UpdateMore();
        CountChanged?.Invoke();
    }
}
