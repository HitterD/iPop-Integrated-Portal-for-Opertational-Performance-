using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// What a person does to rows: read, Done, Delete, snooze — each on the whole group (POST /groups/actions).
public partial class Notifications
{
    private const int MaxKeysPerAction = 200;

    /// <paramref name="upTo"/>: news that arrived after the person looked is not touched.
    private async Task<bool> GroupActionAsync(string action, IReadOnlyCollection<string> keys, DateTime? upTo, DateTime? until = null)
    {
        try
        {
            foreach (var chunk in keys.Chunk(MaxKeysPerAction))
            {
                using var res = await Auth.SendAsync(HttpMethod.Post, "/api/notifications/v1/groups/actions", new { action, keys = chunk, upTo, until });
                if (!res.IsSuccessStatusCode) return false;
            }
            return true;
        }
        catch { return false; }
    }

    private void CountUnread(NotificationItemDto n, int by)
    {
        // Mail tagged INFO is not on the badge, so reading it changes no number.
        if (n.Tags.Count == 1 && n.Tags[0] == "INFO") return;
        static void Add(Dictionary<string, int> counts, string key, int by) => counts[key] = Math.Max(0, counts.GetValueOrDefault(key) + by);
        unreadCount = Math.Max(0, unreadCount + by);
        Add(unreadByCategory, n.Category, by);
        foreach (var tag in n.Tags) Add(unreadByTag, tag.ToLowerInvariant(), by);
    }

    private void CountGone(NotificationItemDto n, int by)
    {
        if (n.IsDone) return;
        if (!n.IsRead) CountUnread(n, by);
        if (n.Needs is not null) needsCount = Math.Max(0, needsCount + by);
    }

    private void ShowCounts()
    {
        SetShellUnread(unreadCount);
        Layout?.SetSubtitle(UnreadLine);
    }

    private async Task MarkReadAsync(NotificationItemDto item)
    {
        if (item.IsRead) return;
        var was = item.UnreadCount;
        CountUnread(item, -1);
        item.UnreadCount = 0;
        ShowCounts();
        pendingReads.Add(item.Key);
        try
        {
            if (!await GroupActionAsync("read", [item.Key], item.AtUtc))
            {
                item.UnreadCount = was;
                CountUnread(item, +1);
                ShowCounts();
            }
        }
        finally
        {
            pendingReads.Remove(item.Key);
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task ToggleReadStatus(NotificationItemDto n)
    {
        if (actionBusy) return;
        actionBusy = true;
        try
        {
            var read = !n.IsRead;
            if (!await GroupActionAsync(read ? "read" : "unread", [n.Key], n.AtUtc))
            {
                Toasts.Show("Couldn’t update notification status.", ToastKind.Error);
                return;
            }
            if (read)
            {
                if (categoryFilter == "unread" && selectedItem?.Key != n.Key)
                {
                    await LeaveRowsAsync([n.Key]);
                    items.RemoveAll(x => x.Key == n.Key);
                }
                CountUnread(n, -1);
                n.UnreadCount = 0;
            }
            else
            {
                n.UnreadCount = 1;
                CountUnread(n, +1);
            }
            ShowCounts();
            // Unread also takes it out of Done.
            if (!read && n.IsDone) await ReloadAsync(keepPages: true);
        }
        finally { actionBusy = false; }
    }

    private Task ToggleReadSelected() => selectedItem is null ? Task.CompletedTask : ToggleReadStatus(selectedItem);

    private async Task MarkAllRead()
    {
        if (actionBusy) return;
        actionBusy = true;
        try
        {
            using var res = await Auth.SendAsync(HttpMethod.Post, "/api/notifications/v1/inbox/read-all", new { });
            if (!res.IsSuccessStatusCode)
            {
                Toasts.Show("Couldn’t mark all notifications as read.", ToastKind.Error);
                return;
            }
            if (categoryFilter == "unread")
            {
                await LeaveRowsAsync(items.Select(i => i.Key).ToList());
                items.Clear();
                selectedItem = null;
                detail = null;
            }
            else if (categoryFilter is not ("snoozed" or "done"))
            {
                foreach (var i in items) i.UnreadCount = 0;
            }
            unreadCount = 0;
            unreadByCategory.Clear();
            unreadByTag.Clear();
            ShowCounts();
            Toasts.ShowDetailed("All Read", "All notifications marked as read", ToastKind.Success, "check-check");
        }
        catch
        {
            Toasts.Show("Couldn’t mark all notifications as read.", ToastKind.Error);
        }
        finally { actionBusy = false; }
    }

    /// The row to open when this one leaves the list: the next one, else the one before.
    private NotificationItemDto? NeighbourOf(string key)
    {
        var i = items.FindIndex(x => x.Key == key);
        return i < 0 ? null : items.ElementAtOrDefault(i + 1) ?? items.ElementAtOrDefault(i - 1);
    }

    /// Slides the rows out and drops them; the preview moves to the neighbour (without reading it), a phone goes back.
    private async Task TakeOffAsync(IReadOnlyCollection<NotificationItemDto> rows)
    {
        var keys = rows.Select(r => r.Key).ToHashSet();
        var openGone = selectedItem is not null && keys.Contains(selectedItem.Key);
        var next = openGone ? NeighbourOf(selectedItem!.Key) : null;
        await LeaveRowsAsync(keys);
        items.RemoveAll(x => keys.Contains(x.Key));
        selectedKeys.ExceptWith(keys);
        foreach (var r in rows) CountGone(r, -1);
        ShowCounts();
        if (!openGone) return;
        if (mDetail) await BackToList();
        detail = null;
        selectedItem = Phone.IsPhone || next is null || keys.Contains(next.Key) ? null : next;
        if (selectedItem is not null) _ = LoadDetailAsync(selectedItem);
    }

    /// Done on a row in the list, "Move to inbox" on one in Done.
    private async Task DoneAsync(IReadOnlyCollection<NotificationItemDto> rows)
    {
        if (rows.Count == 0 || actionBusy) return;
        actionBusy = true;
        try
        {
            var back = rows.First().IsDone;
            var keys = rows.Select(r => r.Key).ToList();
            var upTo = rows.Max(r => r.AtUtc);
            if (!await GroupActionAsync(back ? "undone" : "done", keys, upTo))
            {
                Toasts.Show(back ? "Couldn’t move it back to your inbox." : "Couldn’t mark as done.", ToastKind.Error);
                return;
            }
            await TakeOffAsync(rows);
            var what = back ? "Moved to inbox" : "Marked as done";
            Toasts.ShowUndo(rows.Count == 1 ? what : $"{rows.Count} {what.ToLowerInvariant()}", () => InvokeAsync(async () =>
            {
                if (!await GroupActionAsync(back ? "done" : "undone", keys, upTo)) Toasts.Show("Couldn’t undo that.", ToastKind.Error);
                await RefreshAfterAsync();
            }), icon: back ? "undo-2" : "check");
            await ReloadAsync(keepPages: true);
        }
        finally { actionBusy = false; }
    }

    private Task DoneOne(NotificationItemDto n) => DoneAsync([n]);

    /// Deletes only when the Undo card goes away unused: there is nothing to bring back afterwards.
    private async Task DeleteAsync(IReadOnlyCollection<NotificationItemDto> rows)
    {
        if (rows.Count == 0 || actionBusy) return;
        actionBusy = true;
        try
        {
            var taken = rows.ToList();
            var keys = taken.Select(r => r.Key).ToList();
            var upTo = taken.Max(r => r.AtUtc);
            await TakeOffAsync(taken);
            foreach (var r in taken) pendingGone[r.Key] = r;
            Toasts.ShowUndo(taken.Count == 1 ? "Notification deleted" : $"{taken.Count} deleted",
                undo: () => InvokeAsync(async () =>
                {
                    foreach (var k in keys) pendingGone.Remove(k);
                    await RefreshAfterAsync();
                }),
                icon: "trash-2",
                commit: () => InvokeAsync(async () =>
                {
                    var ok = await GroupActionAsync("delete", keys, upTo);
                    foreach (var k in keys) pendingGone.Remove(k);
                    if (ok) return;
                    Toasts.Show(keys.Count == 1 ? "Could not delete notification." : "Couldn’t delete selected notifications.", ToastKind.Error);
                    await RefreshAfterAsync();
                }));
        }
        finally { actionBusy = false; }
    }

    private Task DeleteOne(NotificationItemDto n) => DeleteAsync([n]);

    /// After an undo or a failure, which can come when this page is already closed.
    private async Task RefreshAfterAsync()
    {
        if (disposed) return;
        await ReloadAsync(keepPages: true);
        StateHasChanged();
    }

    private async Task BulkMarkRead()
    {
        var rows = items.Where(x => selectedKeys.Contains(x.Key)).ToList();
        if (rows.Count == 0 || actionBusy) return;
        actionBusy = true;
        try
        {
            if (!await GroupActionAsync("read", rows.Select(r => r.Key).ToList(), rows.Max(r => r.AtUtc)))
            {
                Toasts.Show("Couldn’t mark notifications as read.", ToastKind.Error);
                return;
            }
            if (categoryFilter == "unread") await LeaveRowsAsync(rows.Select(r => r.Key).ToList());
            foreach (var r in rows) r.UnreadCount = 0;
            if (categoryFilter == "unread" && selectedItem is not null && selectedKeys.Contains(selectedItem.Key))
            {
                selectedItem = null;
                detail = null;
            }
            EndSelecting();
            Toasts.Show("Notifications marked as read.", ToastKind.Success);
            await ReloadAsync(keepPages: true);
        }
        finally { actionBusy = false; }
    }

    private async Task BulkDone()
    {
        var rows = items.Where(x => selectedKeys.Contains(x.Key)).ToList();
        await DoneAsync(rows);
        if (!items.Any(x => selectedKeys.Contains(x.Key))) EndSelecting();
    }

    private async Task BulkDelete()
    {
        var rows = items.Where(x => selectedKeys.Contains(x.Key)).ToList();
        await DeleteAsync(rows);
        EndSelecting();
    }

    private async Task SnoozeUntilTime(DateTime utc, string label)
    {
        var item = selectedItem;
        if (item is null || actionBusy) return;
        actionBusy = true;
        try
        {
            if (!await GroupActionAsync("snooze", [item.Key], item.AtUtc, utc))
            {
                Toasts.Show("Couldn’t snooze notification.", ToastKind.Error);
                return;
            }
            item.SnoozedUntil = utc;
            if (categoryFilter != "snoozed") await TakeOffAsync([item]);
            Toasts.ShowUndo($"Snoozed. It’ll come back {label}", () => InvokeAsync(async () =>
            {
                if (!await GroupActionAsync("unsnooze", [item.Key], item.AtUtc)) Toasts.Show("Couldn’t unsnooze notification.", ToastKind.Error);
                await RefreshAfterAsync();
            }), icon: "alarm-clock");
            await ReloadAsync(keepPages: true);
        }
        finally { actionBusy = false; }
    }

    private async Task UnsnoozeSelected()
    {
        var item = selectedItem;
        if (item is null || actionBusy) return;
        actionBusy = true;
        try
        {
            if (!await GroupActionAsync("unsnooze", [item.Key], item.AtUtc))
            {
                Toasts.Show("Couldn’t unsnooze notification.", ToastKind.Error);
                return;
            }
            item.SnoozedUntil = null;
            Toasts.ShowDetailed("Unsnoozed", "Moved back to your notifications", ToastKind.Success, "check");
            await ReloadAsync(keepPages: true);
        }
        finally { actionBusy = false; }
    }

    /// Micro #9: rows about to disappear slide out before the list drops them.
    private async Task LeaveRowsAsync(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0 || keys.Count > 30) return; // a mass removal just closes the gap
        try { await Task.WhenAll(keys.Select(k => JS.InvokeVoidAsync("ipopMicro.leaveSelector", $".notifs-row[data-nkey=\"{k}\"]").AsTask())); }
        catch { /* motion is optional */ }
    }
}
