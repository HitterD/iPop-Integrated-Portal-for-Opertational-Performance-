using System.Net.Http.Json;
using IPop.Web.Components;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// Choosing what to look at, the keyboard, menus and preferences.
public partial class Notifications
{
    private bool moreMenuOpen;
    private (double X, double Y)? moreMenuAt;
    private ContextMenu? moreMenu;
    /// People whose URGENT does not count for me; read when the "…" menu of an URGENT mail opens.
    private HashSet<Guid> notUrgentSenders = [];

    private async Task LoadPreferences()
    {
        try
        {
            var pref = await Auth.GetAsync<PrefResponseDto>("/api/notifications/v1/preferences");
            if (pref is not null)
            {
                quietHoursEnabled = pref.QuietHoursEnabled;
                if (!string.IsNullOrWhiteSpace(pref.QuietStart)) quietStart = pref.QuietStart!;
                if (!string.IsNullOrWhiteSpace(pref.QuietEnd)) quietEnd = pref.QuietEnd!;
                quietDays = pref.QuietDays;
                allowImportant = pref.AllowImportant;
                mutedCategories = NotificationCategories.ParseMuted(pref.MutedTypes);
            }
        }
        catch { }
    }

    /// The tag filter is kept on the account, so the Notifier can use the same one.
    private async Task LoadTagFilter()
    {
        try
        {
            var focus = await Auth.GetAsync<FocusDto>("/api/notifications/v1/preferences/focus");
            foreach (var t in focus?.TagFilter ?? [])
                if (TagNames.Contains(t.ToUpperInvariant())) tagFilter.Add(t.ToUpperInvariant());
        }
        catch { }
    }

    private async Task SaveTagFilter()
    {
        try
        {
            using var res = await Auth.SendAsync(HttpMethod.Put, "/api/notifications/v1/preferences/focus",
                new { tagFilter = TagNames.Where(tagFilter.Contains).Select(t => t.ToLowerInvariant()).ToList() });
            if (!res.IsSuccessStatusCode) Toasts.Show("Couldn’t save the tag filter for next time.", ToastKind.Error);
        }
        catch { Toasts.Show("Couldn’t save the tag filter for next time.", ToastKind.Error); }
    }

    private async Task ToggleTag(string tag)
    {
        if (!tagFilter.Remove(tag)) tagFilter.Add(tag);
        EndSelecting();
        _ = SaveTagFilter();
        await ReloadAsync();
    }

    /// Phone: a tag chip stands in the same row as the views, so it looks through all notifications.
    private Task PhoneTag(string tag)
    {
        categoryFilter = "all";
        return ToggleTag(tag);
    }

    private async Task ClearTags()
    {
        tagFilter.Clear();
        _ = SaveTagFilter();
        await ReloadAsync();
    }

    private async Task SyncLivePreferencesAsync()
    {
        suppressPrefsReload = true;
        try { await Notifs.LoadPreferencesAsync(); }
        finally { suppressPrefsReload = false; }
    }

    private async Task SetCategory(string cat)
    {
        if (cat == categoryFilter && !selecting) return;
        categoryFilter = cat;
        selectedItem = null;
        detail = null;
        EndSelecting();
        await ReloadAsync();
    }

    private async Task PhoneCategory(string cat)
    {
        var tagged = tagFilter.Count > 0;
        if (tagged)
        {
            tagFilter.Clear();
            _ = SaveTagFilter();
        }
        // The same view without its tags is another list: SetCategory would not reload it.
        if (tagged && cat == categoryFilter) await ReloadAsync();
        else await SetCategory(cat);
    }

    // ---- Opening a row ----
    private void SelectNotification(NotificationItemDto item)
    {
        var changed = selectedItem?.Key != item.Key;
        selectedItem = item;
        chosenKey = item.Key;
        linkedKey = null;
        showPrefs = false;
        if (changed)
        {
            replyText = "";
            revealedKey = null;
            unreadChatKey = item.IsRead ? null : item.Key;
            _ = LoadDetailAsync(item);
        }
        _ = InvokeAsync(async () => { await OpenMobileDetail(); StateHasChanged(); });
        if (!item.IsRead) _ = MarkReadAsync(item);
    }

    // ---- Select mode (Mail-style "Select" → tap rows → act on the footer) ----
    private bool AllSelected => items.Count > 0 && items.All(x => selectedKeys.Contains(x.Key));

    private void SelectAllToggle()
    {
        if (AllSelected) selectedKeys.Clear();
        else selectedKeys = items.Select(x => x.Key).ToHashSet();
    }

    private void EndSelecting()
    {
        selecting = false;
        selectedKeys.Clear();
    }

    private void RowClick(NotificationItemDto n)
    {
        if (selecting) ToggleItemSelection(n.Key);
        else SelectNotification(n);
    }

    private void ToggleItemSelection(string key)
    {
        if (!selectedKeys.Add(key)) selectedKeys.Remove(key);
    }

    /// Enter/Space open; J/K next and previous; E Done; U read or unread; H snooze (mockup 2026-12-23).
    private async Task RowKey(KeyboardEventArgs e, NotificationItemDto n)
    {
        if (e.CtrlKey || e.AltKey || e.MetaKey) return;
        if (e.Key is "Enter" or " ") { RowClick(n); return; }
        if (selecting) return;
        switch (e.Key.ToLowerInvariant())
        {
            case "j" or "k":
                var at = items.FindIndex(x => x.Key == n.Key);
                if (at < 0 || items.ElementAtOrDefault(at + (e.Key.ToLowerInvariant() == "j" ? 1 : -1)) is not { } other) return;
                SelectNotification(other);
                await FocusRowAsync(other.Key);
                break;
            case "e":
                var next = NeighbourOf(n.Key);
                await DoneOne(n);
                if (next is not null) await FocusRowAsync(next.Key);
                break;
            case "u": await ToggleReadStatus(n); break;
            case "h":
                selectedItem = n;
                _ = LoadDetailAsync(n);
                snoozeMenuOpen = true;
                snoozeMenuAt = (-1, -1);
                break;
        }
    }

    private async Task FocusRowAsync(string key)
    {
        StateHasChanged();
        try { if (module is not null) await module.InvokeVoidAsync("focusRow", root, key); }
        catch { /* focus is a convenience */ }
    }

    // ---- Phone rows ----
    private void PhoneOpen(string key) { if (Find(key) is { } n) SelectNotification(n); }
    private Task PhoneToggleRead(string key) => Find(key) is { } n ? ToggleReadStatus(n) : Task.CompletedTask;
    private Task PhoneDone(string key) => Find(key) is { } n ? DoneOne(n) : Task.CompletedTask;

    /// Swipe → Snooze: the same options as the detail bar's menu, as a bottom sheet.
    private void PhoneSnoozeAsk(string key)
    {
        if (Find(key) is not { } n) return;
        selectedItem = n;
        snoozeMenuOpen = true;
    }

    // ---- Menus ----
    /// A choice is run by the menu, which only renders itself: the page has to be told.
    private Func<Task> FromMenu(Func<Task> act) => async () => { await act(); StateHasChanged(); };

    private void OpenSnoozeMenu(MouseEventArgs e)
    {
        snoozeMenuOpen = true;
        // Keyboard activation has no pointer position.
        snoozeMenuAt = e.ClientY <= 0 ? (-1, -1) : (e.ClientX - 150, e.ClientY + 14);
    }

    private async Task PlaceMenuAsync(ContextMenu menu, (double X, double Y) at)
    {
        // No pointer: under the detail toolbar, on the right.
        if (at.Y < 0) at = (await JS.InvokeAsync<double>("ipop.viewportWidth") - 280, 170);
        await menu.OpenAsync(Math.Max(8, at.X), at.Y);
        try { if (module is not null) await module.InvokeVoidAsync("focusMenu"); }
        catch { /* focus is a convenience */ }
    }

    private IReadOnlyList<ContextMenu.Item> SnoozeItems
    {
        get
        {
            var list = new List<ContextMenu.Item>
            {
                ContextMenu.Item.Header("Snooze until"),
                new("In 1 hour", "clock", FromMenu(() => SnoozeUntilTime(DateTime.UtcNow.AddHours(1), "in an hour"))),
                new($"This evening ({EveningTarget:HH:mm}{(EveningTarget.Date == DateTime.Today ? "" : ", tomorrow")})", "sunset", FromMenu(SnoozeTonight)),
                new($"Tomorrow morning ({DateTime.Today.AddDays(1).AddHours(8):ddd} 08:00)", "sunrise", FromMenu(SnoozeTomorrow)),
                new($"Next week ({NextMonday:ddd d MMM}, 08:00)", "calendar", FromMenu(SnoozeNextWeek)),
            };
            if (selectedItem is not null && IsSnoozed(selectedItem))
            {
                list.Add(ContextMenu.Item.Divider());
                list.Add(new("Unsnooze", "alarm-clock-off", FromMenu(UnsnoozeSelected)));
            }
            return list;
        }
    }

    private static DateTime EveningTarget
    {
        get
        {
            var t = DateTime.Today.AddHours(20);
            return t <= DateTime.Now ? t.AddDays(1) : t;
        }
    }

    private static DateTime NextMonday
    {
        get
        {
            var days = ((int)DayOfWeek.Monday - (int)DateTime.Today.DayOfWeek + 7) % 7;
            return DateTime.Today.AddDays(days == 0 ? 7 : days).AddHours(8);
        }
    }

    private Task SnoozeTonight()
    {
        var target = EveningTarget;
        return SnoozeUntilTime(target.ToUniversalTime(), target.Date == DateTime.Today ? "this evening at 20:00" : "tomorrow at 20:00");
    }

    private Task SnoozeTomorrow() => SnoozeUntilTime(DateTime.Today.AddDays(1).AddHours(8).ToUniversalTime(), "tomorrow at 08:00");

    private Task SnoozeNextWeek() => SnoozeUntilTime(NextMonday.ToUniversalTime(), "next Monday at 08:00");

    /// Only official mail tags reach a notification, so an URGENT row is a mail.
    private static bool CanDemote(NotificationItemDto n) => n.ActorId is not null && n.Tags.Contains("URGENT");

    private async Task OpenMoreMenu(MouseEventArgs e)
    {
        if (selectedItem is { } n && CanDemote(n))
        {
            var rules = await Auth.GetAsync<List<SenderRuleDto>>("/api/notifications/v1/sender-rules");
            notUrgentSenders = rules?.Select(r => r.UserId).ToHashSet() ?? [];
        }
        moreMenuOpen = true;
        moreMenuAt = e.ClientY <= 0 ? (-1, -1) : (e.ClientX - 200, e.ClientY + 14);
    }

    private IReadOnlyList<ContextMenu.Item> MoreItems
    {
        get
        {
            var list = new List<ContextMenu.Item>();
            if (selectedItem is not { } n) return list;
            // The phone's bar has no room for Mute.
            if (Phone.IsPhone)
            {
                var muted = mutedCategories.Contains(n.Category);
                list.Add(new(MuteLabel(n.Category, muted), muted ? "bell" : "bell-off", FromMenu(() => ToggleMuteCategory(n.Category))));
            }
            if (CanDemote(n))
                list.Add(notUrgentSenders.Contains(n.ActorId!.Value)
                    ? new("Treat as urgent from this sender again", "shield-check", FromMenu(() => SetSenderRule(n, false)))
                    : new("Don’t treat as urgent from this sender", "shield-off", FromMenu(() => SetSenderRule(n, true))));
            if (list.Count > 0) list.Add(ContextMenu.Item.Divider());
            list.Add(new("Delete", "trash-2", FromMenu(() => DeleteOne(n)), Danger: true));
            return list;
        }
    }

    private async Task<bool> SendSenderRuleAsync(Guid sender, bool demote)
    {
        try
        {
            using var res = await Auth.SendAsync(demote ? HttpMethod.Put : HttpMethod.Delete, $"/api/notifications/v1/sender-rules/{sender}", null);
            if (!res.IsSuccessStatusCode) return false;
            if (demote) notUrgentSenders.Add(sender); else notUrgentSenders.Remove(sender);
            return true;
        }
        catch { return false; }
    }

    /// Applies to mail that arrives from now on; rows already here stay as they are.
    private async Task SetSenderRule(NotificationItemDto n, bool demote)
    {
        var sender = n.ActorId!.Value;
        var who = IPop.Application.PersonName.First(n.ActorName);
        if (!await SendSenderRuleAsync(sender, demote))
        {
            Toasts.Show("Couldn’t change this sender.", ToastKind.Error);
            return;
        }
        Toasts.ShowUndo(demote ? $"New URGENT mail from {who} won’t be treated as urgent" : $"URGENT mail from {who} counts again",
            () => SendSenderRuleAsync(sender, !demote), icon: demote ? "shield-off" : "shield-check");
    }

    private async Task TogglePrefs()
    {
        showPrefs = !showPrefs;
        if (showPrefs) await OpenMobileDetail();
        else if (mDetail) await BackToList();
    }

    // ---- Phone list/detail (see .scratch/backup-mobile/CONTRACT.md) ----
    private async Task OpenMobileDetail()
    {
        if (mDetail) return;
        try
        {
            if (!await JS.InvokeAsync<bool>("ipop.mobile.isMobile")) return;
            mRef ??= Microsoft.JSInterop.DotNetObjectReference.Create(this);
            mDetail = true;
            await JS.InvokeAsync<bool>("ipop.mobile.pushDetail", mRef, nameof(CloseMobileDetail));
        }
        catch { }
    }

    private async Task BackToList()
    {
        if (!mDetail) return;
        mDetail = false;
        if (showPrefs) showPrefs = false;
        try { await JS.InvokeVoidAsync("ipop.mobile.popDetail"); } catch { }
    }

    /// Phone/browser Back popped our history entry.
    [JSInvokable]
    public Task CloseMobileDetail()
    {
        mDetail = false; showPrefs = false;
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// Keeps the person's own quiet hours, days and "allow important"; turns them on with 22:00–07:00 only the first time.
    private async Task ToggleDnd()
    {
        if (actionBusy) return;
        actionBusy = true;
        quietHoursEnabled = !quietHoursEnabled;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Put, "/api/notifications/v1/preferences", new
            {
                quietHoursEnabled,
                quietStart,
                quietEnd,
                quietDays = quietDays ?? "",
                allowImportant,
                mutedTypes = string.Join(',', mutedCategories)
            });
            if (!res.IsSuccessStatusCode)
            {
                quietHoursEnabled = !quietHoursEnabled;
                Toasts.Show("Couldn’t change Do Not Disturb.", ToastKind.Error);
                return;
            }
            Toasts.ShowDetailed("Do Not Disturb", quietHoursEnabled ? $"On from {quietStart} to {quietEnd}. Notifications still collect here." : "Off", ToastKind.Success, "moon");
            await SyncLivePreferencesAsync();
        }
        catch
        {
            quietHoursEnabled = !quietHoursEnabled;
            Toasts.Show("Couldn’t change Do Not Disturb.", ToastKind.Error);
        }
        finally { actionBusy = false; }
    }

    private async Task ToggleMuteCategory(string type)
    {
        if (actionBusy) return;
        actionBusy = true;
        var next = !mutedCategories.Contains(type);
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Post, "/api/notifications/v1/preferences/mute-type", new { type, muted = next });
            if (!res.IsSuccessStatusCode)
            {
                Toasts.Show("Couldn’t update category preference.", ToastKind.Error);
                return;
            }
            if (next) mutedCategories.Add(type);
            else mutedCategories.Remove(type);
            Toasts.ShowDetailed(next ? "Muted" : "Unmuted", next ? $"{CategoryName(type)} won’t pop up or play sounds. They still collect here." : $"{CategoryName(type)} notifications are back on.", ToastKind.Success, next ? "bell-off" : "bell");
            await SyncLivePreferencesAsync();
        }
        catch
        {
            Toasts.Show("Couldn’t update category preference.", ToastKind.Error);
        }
        finally { actionBusy = false; }
    }

    private async Task OnSearchChanged()
    {
        searchCts?.Cancel();
        searchCts?.Dispose();
        var t = new CancellationTokenSource();
        searchCts = t;
        try { await Task.Delay(250, t.Token); }
        catch (OperationCanceledException) { return; }
        selectedKeys.Clear();
        await ReloadAsync();
        StateHasChanged();
    }

    private Task PhoneSearch(string q) { searchQuery = q; return OnSearchChanged(); }

    private int CountCategory(string catId) => catId switch
    {
        "all" or "unread" => unreadCount,
        "needs" => needsCount,
        "snoozed" => snoozedCount,
        "done" => 0,
        _ => unreadByCategory.GetValueOrDefault(catId),
    };

    private record PrefResponseDto(bool QuietHoursEnabled, string? QuietStart, string? QuietEnd, string? MutedTypes, string? QuietDays, bool AllowImportant);
    private record FocusDto(List<string>? TagFilter);
    private record SenderRuleDto(Guid UserId);
}
