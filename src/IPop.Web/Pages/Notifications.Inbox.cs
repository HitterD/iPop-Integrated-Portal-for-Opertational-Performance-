using System.Net.Http.Json;
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// Loading the groups: first load, paging, live refresh and what is held back while the reader is scrolled down.
public partial class Notifications
{
    /// Rows the server still calls unread while the read is on its way.
    private readonly HashSet<string> pendingReads = [];
    /// Rows taken off the list whose Done or Delete the server has not heard about yet.
    private readonly Dictionary<string, NotificationItemDto> pendingGone = [];
    private bool suppressLiveReload;
    private int reloadSeq;
    private string shownQuery = "";
    /// News that would move the list under the reader's eyes waits behind the "N new" button.
    private int pendingNew;
    /// Something changed while the list was loading: it is read once more when that is done.
    private bool liveMissed;

    protected override async Task OnInitializedAsync()
    {
        Layout?.SetHeader("Notifications", "Notification center");
        try
        {
            await Task.WhenAll(LoadPreferences(), LoadTagFilter());
            await ReloadAsync();
        }
        finally { firstLoad.TrySetResult(); }
        Notifs.UnreadChanged += OnLiveInboxChanged;
        Notifs.InboxSynced += OnLiveInboxChanged;
        Notifs.PreferencesChanged += OnLivePreferencesChanged;
    }

    private void OnLiveInboxChanged()
    {
        if (suppressLiveReload) return;
        _ = InvokeAsync(async () =>
        {
            await LiveRefreshAsync();
            StateHasChanged();
        });
    }

    private void OnLivePreferencesChanged()
    {
        if (suppressPrefsReload) return;
        _ = InvokeAsync(async () =>
        {
            await LoadPreferences();
            StateHasChanged();
        });
    }

    private void SetShellUnread(int count)
    {
        suppressLiveReload = true;
        try { Notifs.SetUnread(count); }
        finally { suppressLiveReload = false; }
    }

    private string View => categoryFilter is "unread" or "needs" or "done" or "snoozed" ? categoryFilter : "all";

    private string CurrentQuery => $"{categoryFilter}|{string.Join(',', TagNames.Where(tagFilter.Contains))}|{searchQuery.Trim()}";

    private string GroupsUrl(int size, NotificationItemDto? after = null)
    {
        var url = $"/api/notifications/v1/groups?view={View}&size={size}";
        if (categoryFilter is not ("all" or "unread" or "needs" or "done" or "snoozed")) url += $"&category={categoryFilter}";
        if (tagFilter.Count > 0) url += "&tag=" + string.Join(',', TagNames.Where(tagFilter.Contains).Select(t => t.ToLowerInvariant()));
        if (!string.IsNullOrWhiteSpace(searchQuery)) url += "&q=" + Uri.EscapeDataString(searchQuery.Trim());
        if (after is not null) url += "&before=" + Uri.EscapeDataString(after.AtUtc.ToString("O")) + "&beforeKey=" + Uri.EscapeDataString(after.Key);
        return url;
    }

    private async Task<GroupListDto?> GetGroupsAsync(string url)
    {
        try
        {
            var r = await Auth.GetResultAsync<GroupListDto>(url);
            return r.IsOk && r.Value?.Items is not null ? r.Value : null;
        }
        catch { return null; }
    }

    private sealed record Fetched(GroupCountsDto? Counts, List<NotificationItemDto> Items, bool HasMore);

    /// Up to <paramref name="target"/> groups, in pages the server accepts. Null = it could not be read.
    private async Task<Fetched?> FetchUpToAsync(int target)
    {
        const int maxServerPageSize = 100;
        var rows = new List<NotificationItemDto>(target);
        var seen = new HashSet<string>();
        GroupCountsDto? counts = null;
        while (true)
        {
            var res = await GetGroupsAsync(GroupsUrl(Math.Min(maxServerPageSize, target - rows.Count), rows.Count > 0 ? rows[^1] : null));
            if (res is null) return null;
            counts ??= res.Counts;
            var added = 0;
            // A group that changed between two pages can come twice.
            foreach (var row in res.Items.Select(ToItem))
                if (seen.Add(row.Key)) { rows.Add(row); added++; }
            if (!res.HasMore || added == 0 || rows.Count >= target) return new(counts, rows, res.HasMore && added > 0);
        }
    }

    private Task ReloadAsync() => ReloadAsync(keepPages: false);

    /// Full reload (first load, refresh, filter or search change, after an action).
    /// keepPages preserves all pages currently loaded (beyond the server's 100-per-request cap).
    private async Task ReloadAsync(bool keepPages)
    {
        var seq = ++reloadSeq;
        var query = CurrentQuery;
        isLoading = true;
        // Another filter's rows must not stand under this one's title, least of all when loading it fails.
        if (query != shownQuery) { items = []; hasMore = false; selectedItem = null; detail = null; }
        shownQuery = query;
        var fetched = await FetchUpToAsync(keepPages ? Math.Max(PageSize, items.Count) : PageSize);
        if (seq != reloadSeq || query != CurrentQuery || disposed) return;
        isLoading = false;
        if (fetched is null)
        {
            loadFailed = true;
            Layout?.SetSubtitle(UnreadLine);
            return;
        }

        loadFailed = false;
        pendingNew = 0;
        ApplyCounts(fetched.Counts, fetched.Items);
        items = Visible(fetched.Items);
        hasMore = fetched.HasMore;
        SetShellUnread(unreadCount);

        if (selectedItem is null && !showPrefs && !Phone.IsPhone && string.IsNullOrEmpty(Open))   // a link opens its own row
        {
            selectedItem = items.FirstOrDefault();
            if (selectedItem is not null) _ = LoadDetailAsync(selectedItem);
        }
        else if (selectedItem is not null)
        {
            var same = Find(selectedItem.Key);
            if (same is not null) Follow(same);
            else if (selectedItem.Key != linkedKey) { selectedItem = null; detail = null; }
        }
        if (liveMissed)
        {
            liveMissed = false;
            await LiveRefreshAsync();
        }
    }

    /// The open row as the server has it now; the preview is read again only when something arrived.
    private void Follow(NotificationItemDto same)
    {
        var changed = same.At != selectedItem!.At || same.Title != selectedItem.Title || same.UpdateCount != selectedItem.UpdateCount;
        selectedItem = same;
        if (changed || detail?.Key != same.Key) _ = LoadDetailAsync(same);
    }

    /// Realtime refresh (SignalR / cross-tab): merges new server rows without dropping the ones already read in the Unread
    /// view or the one open in the preview, and without moving the list while the reader is further down.
    private async Task LiveRefreshAsync()
    {
        if (isLoading) { liveMissed = true; return; }
        var seq = ++reloadSeq;
        var query = CurrentQuery;
        try
        {
            var fetched = await FetchUpToAsync(Math.Max(PageSize, items.Count));
            if (seq != reloadSeq || query != CurrentQuery || disposed) return;
            if (fetched is null) { loadFailed = true; return; }
            var gone = await DeletedAsync(fetched.Items);
            if (await OpenRowLeftAsync(fetched.Items, gone) is { } left) gone.Add(left);
            var scrolled = items.Count > 0 && await ScrollTopAsync() > 40;
            if (seq != reloadSeq || disposed) return;
            loadFailed = false;
            var closePreview = false;
            if (gone.Count > 0)
            {
                items.RemoveAll(x => gone.Contains(x.Key));
                selectedKeys.ExceptWith(gone);
                if (selectedItem is not null && gone.Contains(selectedItem.Key))
                {
                    selectedItem = null;
                    detail = null;
                    detailSeq++;   // a preview still loading for it must not come back
                    closePreview = !showPrefs;
                }
            }

            ApplyCounts(fetched.Counts, fetched.Items);
            var fresh = Visible(fetched.Items);
            pendingNew = 0;
            if (scrolled) fresh = HoldBack(fresh);
            items = MergeLiveItems(items, fresh, categoryFilter, selectedItem?.Key, fetched.HasMore);
            hasMore = fetched.HasMore;

            if (selectedItem is not null)
            {
                if (Find(selectedItem.Key) is { } same) Follow(same);
            }
            else if (!showPrefs && !Phone.IsPhone)
            {
                selectedItem = items.FirstOrDefault();
                if (selectedItem is not null) _ = LoadDetailAsync(selectedItem);
            }
            if (closePreview) await BackToList();   // phone: the preview covers the whole screen
        }
        catch { loadFailed = true; }
    }

    /// New rows and rows with news stay where (and as) they were; the button counts them.
    private List<NotificationItemDto> HoldBack(List<NotificationItemDto> fresh)
    {
        var shown = items.ToDictionary(i => i.Key);
        var kept = new List<NotificationItemDto>(fresh.Count);
        foreach (var f in fresh)
        {
            var old = shown.GetValueOrDefault(f.Key);
            // Older rows that only now fit on the page are not news.
            if (old is null ? f.AtUtc > items[0].AtUtc : f.AtUtc > old.AtUtc)
            {
                pendingNew++;
                if (old is not null) kept.Add(old);
            }
            else kept.Add(f);
        }
        return kept;
    }

    private async Task ShowNewAsync()
    {
        pendingNew = 0;
        try { if (module is not null) await module.InvokeVoidAsync("toTop", root); } catch { /* motion is optional */ }
        await ReloadAsync(keepPages: true);
    }

    private async Task<double> ScrollTopAsync()
    {
        try { return module is null ? 0 : await module.InvokeAsync<double>("scrollTop", root); }
        catch { return 0; }
    }

    /// Rows on screen that the server no longer returns: most are only read, done or further down, but some were deleted
    /// (another tab, or removed from a private topic). Asks which; when that fails, nothing counts as deleted.
    private async Task<HashSet<string>> DeletedAsync(List<NotificationItemDto> fresh)
    {
        var missing = items.ExceptBy(fresh.Select(f => f.Key), i => i.Key).ToList();
        if (missing.Count == 0) return [];
        try
        {
            var still = new HashSet<Guid>();
            foreach (var ids in missing.Select(m => m.Id).Chunk(200))   // the server answers for at most 200 at once
            {
                using var res = await Auth.SendAsync(HttpMethod.Post, "/api/notifications/v1/inbox/existing", new { requestIds = ids });
                if (!res.IsSuccessStatusCode || await res.Content.ReadFromJsonAsync<List<Guid>>() is not { } existing) return [];
                still.UnionWith(existing);
            }
            return missing.Where(m => !still.Contains(m.Id)).Select(m => m.Key).ToHashSet();
        }
        catch { return []; }
    }

    /// The open row stays although the list no longer returns it: it was read, resolved or lies further down. Snoozed or
    /// done elsewhere (the Notifier, another tab) it must go like any other row, so the server is asked which. Returns its
    /// key when it left this view; else its unread count is brought up to date. A failed question changes nothing.
    private async Task<string?> OpenRowLeftAsync(List<NotificationItemDto> fresh, HashSet<string> gone)
    {
        if (selectedItem is not { } open || gone.Contains(open.Key) || fresh.Any(f => f.Key == open.Key)) return null;
        if (open.Key == linkedKey && linkedAway) return null;   // the link opened it although it was done or snoozed
        try
        {
            var history = await Auth.GetAsync<GroupStateDto>($"/api/notifications/v1/groups/{Uri.EscapeDataString(open.Key)}");
            if (history?.Items is not { Count: > 0 } rows) return null;
            var now = DateTime.UtcNow;
            var notDone = rows.Where(r => r.DoneAt is null).ToList();
            var active = notDone.Where(r => r.SnoozedUntil is not { } until || Utc(until) <= now).ToList();
            var stillHere = categoryFilter switch
            {
                "snoozed" => active.Count < notDone.Count,
                "done" => notDone.Count == 0,
                _ => active.Count > 0,
            };
            if (!stillHere) return open.Key;
            open.UnreadCount = active.Count(r => !r.IsRead);
            return null;
        }
        catch { return null; }
    }

    private sealed record GroupStateDto(List<RowStateDto>? Items);
    private sealed record RowStateDto(bool IsRead, DateTime? SnoozedUntil = null, DateTime? DoneAt = null);

    internal static List<NotificationItemDto> MergeLiveItems(
        List<NotificationItemDto> current,
        List<NotificationItemDto> fresh,
        string categoryFilter,
        string? selectedKey,
        bool hasMoreFromServer = false)
    {
        var freshByKey = new Dictionary<string, NotificationItemDto>(fresh.Count);
        foreach (var f in fresh) freshByKey.TryAdd(f.Key, f);

        var merged = new List<NotificationItemDto>(current.Count + fresh.Count);
        var seen = new HashSet<string>(current.Count + fresh.Count);
        var tailAt = hasMoreFromServer && fresh.Count > 0 ? fresh[^1].At : (DateTime?)null;

        foreach (var existing in current)
        {
            if (freshByKey.TryGetValue(existing.Key, out var updated))
            {
                merged.Add(updated);
                seen.Add(updated.Key);
            }
            else if (categoryFilter == "unread" && existing.IsRead)
            {
                merged.Add(existing);
                seen.Add(existing.Key);
            }
            else if (selectedKey is not null && existing.Key == selectedKey)
            {
                if (categoryFilter == "unread") existing.UnreadCount = 0;
                merged.Add(existing);
                seen.Add(existing.Key);
            }
            else if (tailAt is { } cut && existing.At < cut)
            {
                merged.Add(existing);
                seen.Add(existing.Key);
            }
        }

        foreach (var f in fresh)
            if (seen.Add(f.Key)) merged.Add(f);

        // A row with news has a new time and moves up, so the oldest row stays last: that is where paging goes on from.
        // (A row held back behind the "N new" button still carries its old time, and so stays where it is.)
        return merged.OrderByDescending(x => x.AtUtc).ToList();
    }

    private async Task LoadMoreAsync()
    {
        if (loadingMore || !hasMore || items.Count == 0) return;
        loadingMore = true;
        var query = CurrentQuery;
        try
        {
            var res = await GetGroupsAsync(GroupsUrl(PageSize, items[^1]));
            if (res is null) { Toasts.Show("Couldn’t load older notifications.", ToastKind.Error); return; }
            if (query != CurrentQuery) return;
            var seen = items.Select(i => i.Key).ToHashSet();
            var added = Visible(res.Items.Select(ToItem).ToList()).Where(i => seen.Add(i.Key)).ToList();
            items.AddRange(added);
            hasMore = res.HasMore && added.Count > 0;
        }
        finally { loadingMore = false; }
    }

    private List<NotificationItemDto> Visible(List<NotificationItemDto> fresh)
    {
        fresh.RemoveAll(i => pendingGone.ContainsKey(i.Key));
        foreach (var i in fresh.Where(i => pendingReads.Contains(i.Key))) i.UnreadCount = 0;
        return fresh;
    }

    /// The numbers beside the views, minus what is being read or taken off right now.
    private void ApplyCounts(GroupCountsDto? counts, IReadOnlyList<NotificationItemDto> fresh)
    {
        if (counts is null) return;
        unreadByCategory = new Dictionary<string, int>(counts.ByCategory ?? [], StringComparer.OrdinalIgnoreCase);
        unreadByTag = new Dictionary<string, int>(counts.ByTag ?? [], StringComparer.OrdinalIgnoreCase);
        (unreadCount, needsCount, snoozedCount) = (counts.Unread, counts.Needs, counts.Snoozed);
        foreach (var n in fresh.Where(n => !n.IsRead && pendingReads.Contains(n.Key))) CountUnread(n, -1);
        foreach (var n in pendingGone.Values) CountGone(n, -1);
        Layout?.SetSubtitle(UnreadLine);
    }

    internal static NotificationItemDto ToItem(GroupRowDto g)
    {
        var l = g.Latest;
        var utc = Utc(g.At);
        return new()
        {
            Key = g.Key, Id = l.Id, Title = l.Title, Body = l.Body, TargetUrl = l.TargetUrl, ActorName = l.ActorName, ActorId = l.ActorId,
            EventType = l.EventType ?? l.Type, RoomType = l.RoomType,
            Category = g.Category, At = utc.ToLocalTime(), AtUtc = utc,
            UnreadCount = g.UnreadCount, UpdateCount = g.UpdateCount, HasMention = g.HasMention,
            // The server names tags in lower case ("urgent"); the chips and checks here use the menu's spelling.
            Tags = g.Tags?.Select(t => t.ToUpperInvariant()).ToList() ?? [],
            Needs = g.Needs, NeedsUntil = l.NeedsUntil is { } until ? Utc(until) : null, IsDone = g.IsDone, SnoozedUntil = g.SnoozedUntil,
        };
    }

    private static DateTime Utc(DateTime at) => at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);

    /// One row of the list: everything about the same thing, described by its newest notification.
    internal sealed class NotificationItemDto
    {
        public required string Key { get; init; }
        /// The newest notification of the group.
        public Guid Id { get; init; }
        public string Title { get; init; } = "";
        public string Body { get; init; } = "";
        public string? TargetUrl { get; init; }
        public string EventType { get; init; } = "";
        public string Category { get; init; } = "system";
        public string? ActorName { get; init; }
        public Guid? ActorId { get; init; }
        public string? RoomType { get; init; }
        public DateTime At { get; init; }
        public DateTime AtUtc { get; init; }
        public int UnreadCount { get; set; }
        public int UpdateCount { get; init; } = 1;
        public bool HasMention { get; init; }
        public IReadOnlyList<string> Tags { get; init; } = [];
        public string? Needs { get; init; }
        /// UTC, of the newest notification.
        public DateTime? NeedsUntil { get; init; }
        public bool IsDone { get; init; }
        public DateTime? SnoozedUntil { get; set; }
        public bool IsRead => UnreadCount == 0;
    }

    // The bell popover (Layout/BellPopover) reads the same answer.
    internal record GroupListDto(List<GroupRowDto> Items, bool HasMore, GroupCountsDto? Counts = null);
    internal record GroupCountsDto(int Unread, int Needs, int Done, int Snoozed,
        Dictionary<string, int>? ByCategory = null, Dictionary<string, int>? ByTag = null);
    internal record GroupRowDto(string Key, string Category, DateTime At, int UnreadCount, int UpdateCount, bool HasMention, List<string>? Tags,
        string? Needs, bool IsDone, DateTime? SnoozedUntil, GroupLatestDto Latest);
    internal record GroupLatestDto(Guid Id, string Type, string Title, string Body, DateTime At, bool IsRead, string? TargetUrl = null,
        Guid? ActorId = null, string? ActorName = null, string? EventType = null, string? RoomType = null, DateTime? NeedsUntil = null);
}
