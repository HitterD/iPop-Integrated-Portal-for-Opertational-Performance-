using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// What happened to a notification elsewhere (read, snoozed, Done, deleted) reaches its popup, its queued item and its
/// "+N other chats" row. Rules: <see cref="PopupSync"/>.
public sealed partial class PopupManager
{
    /// Live chat cards whose inbox row was seen unread (the row appears a moment after the card).
    private readonly HashSet<Notice> seenOpen = new(ReferenceEqualityComparer.Instance);
    /// Closed because they were read elsewhere: watched for a snooze that follows.
    private readonly ReadWatch<Notice> readAway = new();

    private static SyncKey? KeyOf(Notice n) =>
        !n.Synthetic ? new(n.Id, null, n.At) : Toasts.RoomOf(n.TargetUrl) is { } room ? new(null, room, n.At) : null;

    private static bool IsEmergencyNotice(Notice n) => n.EventType == "chat.emergency";

    /// Everything on screen or waiting to be, for <see cref="PopupSync.ReadAsync"/>.
    public void SyncKeys(HashSet<SyncKey> keys, HashSet<SyncKey> deletedOnly, HashSet<SyncKey> tellDone, HashSet<SyncKey> snoozedOnly)
    {
        foreach (var w in open.Where(w => !w.IsDisposed))
        {
            if (KeyOf(w.Notice) is not { } key) continue;
            keys.Add(key);
            if (w.Manual) deletedOnly.Add(key);
            else if (PopupSync.DoneMatters(w.Acted, IsEmergencyNotice(w.Notice), w.Notice.Again)) tellDone.Add(key);
        }
        foreach (var n in waiting.Concat(backlog).Concat(chats.Others))
        {
            if (KeyOf(n) is not { } key) continue;
            keys.Add(key);
            if (PopupSync.DoneMatters(emergency: IsEmergencyNotice(n), again: n.Again)) tellDone.Add(key);
        }
        foreach (var n in dueAgain.Select(d => d.Notice))
        {
            if (KeyOf(n) is not { } key) continue;
            keys.Add(key);
            tellDone.Add(key); // Done is not brought back; only read is
        }
        readAway.Expire(DateTime.UtcNow);
        foreach (var n in readAway.Items)
            if (KeyOf(n) is { } key && keys.Add(key)) snoozedOnly.Add(key);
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
            return PopupSync.Closes(state, manual, busy, acted, IsEmergencyNotice(n), n.Synthetic, seenOpen.Contains(n), n.Again);
        }
        // Snoozed elsewhere: the server only hides it, so the app brings it back when the snooze ends.
        var later = new List<(Notice, DateTime)>();
        void Left(Notice n)
        {
            if (Answer(n) is { State: ServerState.Snoozed, SnoozedUntil: { } until }) later.Add((n, until));
            else if (Answer(n).State == ServerState.Read) readAway.Add(n, DateTime.UtcNow);
        }
        bool Drop(Notice n)
        {
            if (!Goes(n)) return false;
            Left(n);
            return true;
        }

        // Read elsewhere earlier and snoozed since.
        foreach (var n in readAway.Items.ToList())
            if (Answer(n) is { State: ServerState.Snoozed, SnoozedUntil: { } until })
            {
                later.Add((n, until));
                readAway.Remove(n);
            }

        // Already snoozed: follow a new snooze time, forget it when it is done or deleted. Unsnoozed elsewhere and read:
        // not due at the old time, but watched, so a new snooze still counts.
        foreach (var due in dueAgain.ToList())
        {
            var answer = Answer(due.Notice);
            if (answer is { State: ServerState.Snoozed, SnoozedUntil: { } until })
                dueAgain[dueAgain.IndexOf(due)] = (due.Notice, until);
            else
            {
                // A made-up chat id whose row was never seen says nothing by being absent.
                var unsnoozed = PopupSync.Unsnoozed(answer.State, due.Due, DateTime.UtcNow) && (!due.Notice.Synthetic || seenOpen.Contains(due.Notice));
                if (!unsnoozed && answer.State is not (ServerState.Done or ServerState.Deleted)) continue;
                dueAgain.Remove(due);
                snoozed.Remove(due.Notice.Id);
                if (unsnoozed) readAway.Add(due.Notice, DateTime.UtcNow);
            }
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
            Left(w.Notice);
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
