using System.Net.Http.Json;
using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// Popups, the queue and toasts follow the server: "notificationsChanged" says only that something changed (read,
/// snoozed, Done, deleted), so the inbox is read again and compared (<see cref="PopupSync"/>). Offline or on an error
/// nothing is closed.
public sealed partial class NotifierApp
{
    private readonly System.Windows.Forms.Timer syncSoon = new();
    private bool syncing, syncAgain;

    /// Restarts the wait, so a burst becomes one read.
    private void SyncSoon()
    {
        syncSoon.Stop();
        syncSoon.Interval = PopupSync.ChangedDelayMs(Random.Shared);
        syncSoon.Start();
    }

    private async Task SyncElsewhereAsync()
    {
        if (feed is not { } current || !api.IsSignedIn || session.IsCancellationRequested) return;
        if (syncing) { syncAgain = true; return; }
        syncing = true;
        try
        {
            var (generation, ct) = (api.Generation, session.Token);
            ToastRecord.Expire(state.Toasts, DateTime.UtcNow);
            var toasts = state.Toasts.ToList();
            HashSet<SyncKey> keys = [], deletedOnly = [], tellDone = [], snoozedOnly = [];
            popups.SyncKeys(keys, deletedOnly, tellDone, snoozedOnly);
            // A toast of something a manual window also shows: the toast still needs the unread answer.
            foreach (var key in toasts.SelectMany(t => t.Keys())) { keys.Add(key); deletedOnly.Remove(key); snoozedOnly.Remove(key); }
            if (keys.Count == 0) return;
            var answers = await PopupSync.ReadAsync(keys, deletedOnly, tellDone,
                async (status, page) => await current.InboxAsync(status, page, PopupSync.PageSize, ct) is { } p
                    ? new SyncPage([.. p.Items.Select(i => new SyncRow(i.Id, i.TargetUrl, SyncRow.Utc(i.At), i.SnoozedUntil is { } until ? SyncRow.Utc(until) : null))], p.Items.Count >= PopupSync.PageSize)
                    : null,
                ids => ExistingAsync(ids, ct), snoozedOnly);
            if (answers is null || ct.IsCancellationRequested || generation != api.Generation || !api.IsSignedIn) return;
            popups.Sync(answers);
            var changed = false;
            foreach (var toast in toasts.Where(state.Toasts.Contains))
            {
                var seen = toast.Seen;
                if (toast.GoneBy(answers))
                {
                    Toasts.Remove(toast.Tag, toast.Group);
                    state.Toasts.Remove(toast);
                    changed = true;
                }
                else changed |= seen != toast.Seen;
            }
            if (changed) state.Save();
        }
        catch (Exception ex) { Log.Warn("sync", ex.GetType().Name + " " + ex.Message); }
        finally
        {
            syncing = false;
            if (syncAgain) { syncAgain = false; SyncSoon(); }
        }
    }

    /// Which of these are still in my inbox (deleted ones are not). null = could not ask.
    private async Task<IReadOnlyCollection<Guid>?> ExistingAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        try
        {
            using var res = await api.SendAsync(HttpMethod.Post, "api/notifications/v1/inbox/existing", new { requestIds = ids }, ct);
            return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<List<Guid>>(IPopClient.Json, ct) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException) { return null; }
    }
}
