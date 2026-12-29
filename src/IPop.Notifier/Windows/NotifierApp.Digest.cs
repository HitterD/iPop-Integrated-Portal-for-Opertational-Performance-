using IPop.Application.Notifications;
using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// "notificationDigest": how many stayed quiet and where. The rows themselves say since when, whether any still needs
/// an action, and what "Mark as read" covers; unreadable rows (or muted kinds) just leave those out.
public sealed partial class NotifierApp
{
    private bool digestOpening;
    private DateTime digestNotBefore;

    /// Written down first, shown by the next tick that may (<see cref="ShowPendingDigest"/>).
    private void OnDigest(DigestEvent d)
    {
        if (d.Total <= 0) return;
        state.Digest = PendingDigest.Join(state.Digest, d);
        state.Save();
        digestNotBefore = DateTime.UtcNow.AddMilliseconds(DigestText.ReadDelayMs(Random.Shared));
    }

    /// Every few seconds, on the UI thread.
    private void ShowPendingDigest()
    {
        if (state.Digest is not { } d || digestOpening || DateTime.UtcNow < digestNotBefore
            || feed is not { Connected: true } current || session.IsCancellationRequested) return;
        if (!popups.CanShowDigest())
        {
            if (d.Waited) return;
            Log.Info("popup", "summary waits: pop-ups paused, busy or no room");
            state.Digest = d with { Waited = true };
            state.Save();
            return;
        }
        _ = OpenDigestAsync(d, current, api.Generation, session.Token);
    }

    private async Task OpenDigestAsync(PendingDigest d, Feed current, long generation, CancellationToken ct)
    {
        digestOpening = true;
        try
        {
            // What is muted now. Unknown = the rows are not used at all, so nothing muted is described or marked read.
            var prefs = await api.GetJsonAsync("api/notifications/v1/preferences", ct);
            var muted = prefs?["mutedTypes"]?.GetValue<string>();
            var quiet = new List<InboxItem>();
            var moved = new List<InboxItem>();   // conversations with a newer message than the summary
            var complete = false;
            for (var page = 1; page <= 5 && !complete && prefs is not null; page++)
            {
                if (await current.InboxAsync("unread", page, 100, ct) is not { } p) break;
                var counted = p.Items.Where(i => DigestText.Counted(i.QuietReason, muted, i.EventType, i.TargetUrl, i.Type, i.PushHeld)).ToList();
                quiet.AddRange(counted.Where(i => d.Covers(SyncRow.Utc(i.At), state.DigestShownAt)));
                moved.AddRange(counted.Where(i => d.MayHaveMoved(SyncRow.Utc(i.At), i.EventType)));
                complete = p.Items.Count < 100 || quiet.Count >= d.Total
                    || (state.DigestShownAt is { } shown && p.Items.Min(i => SyncRow.Utc(i.At)) <= shown);
            }
            // It changed or may not show any more while the rows were read: the next tick looks again.
            if (ct.IsCancellationRequested || generation != api.Generation || !ReferenceEquals(state.Digest, d) || !popups.CanShowDigest()) return;

            // Newest first from the server: the summary counts what came in since the last one.
            var rows = d.Recount(quiet.OrderByDescending(i => i.At), moved.OrderBy(i => i.At), i => NotificationCategory.Of(i.EventType, i.TargetUrl));
            // A moved conversation only tells when its newest message came, not since when it waits.
            var since = rows.Where(i => SyncRow.Utc(i.At) <= d.At).Select(i => (DateTime?)SyncRow.Utc(i.At).ToLocalTime()).Min();
            var (total, by) = (d.Total, d.ByCategory);
            if (d.Waited && complete)
            {
                // Read, Done or snoozed while it waited: those are not news any more.
                total = rows.Count;
                by = rows.GroupBy(i => NotificationCategory.Of(i.EventType, i.TargetUrl)).ToDictionary(g => g.Key, g => g.Count());
            }
            state.Digest = null;
            if (total == 0)
            {
                Log.Info("popup", "summary dropped: everything in it was dealt with while it waited");
                state.Save();
                return;
            }
            var known = complete && rows.Count > 0;
            var owed = known ? rows.Count(i => InboxThreads.Owes(i.Needs, i.NeedsResolvedAt, i.NeedsUntil, i.Body, DateTime.UtcNow)) : (int?)null;
            var note = DigestText.Note(known ? since : null, owed, DateTime.Now);
            popups.ShowDigest(new Notice(Guid.NewGuid(), "system", "system.digest", DigestText.Title(total),
                string.Join("\n", new[] { DigestText.Categories(by), note }.Where(x => x.Length > 0)), "normal", "/notifications", d.At)
            { Synthetic = true, DigestIds = known ? [.. rows.Select(i => i.Id)] : null });
            state.DigestShownAt = d.At;
            state.Save();
            Log.Info("popup", $"summary shown: {total}{(d.Waited ? " (had waited)" : "")}");
        }
        catch (OperationCanceledException) { }
        finally { digestOpening = false; }
    }
}
