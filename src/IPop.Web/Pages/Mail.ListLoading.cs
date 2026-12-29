using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// The folder list: loading a page, "Load more" and refreshing what is on screen.
public partial class Mail
{
    /// The plain first page of a folder (no search or filters) is what a return visit shows
    /// while it refreshes. Memory only: summaries carry body snippets.
    private string? ListCacheKey(int p) =>
        p == 1 && string.IsNullOrWhiteSpace(search) && tabFilter is not ("unread" or "starred") && !starOnly && labelFilter is null
        && tagFilter is null && advDateFrom is null && advDateTo is null && !advHasAttachment ? $"mail.{activeFolder}" : null;

    /// Bumped by every list reset (folder, tab, label, search, filters). A response that started
    /// under an older generation is dropped: checking only folder + search let a slow load for the
    /// previous tab/label/filter overwrite the new list, and a late "Load more" append old rows.
    private int _listGen;

    /// Re-reads every page already on screen (1..page). Refreshing with LoadPage(page) after an
    /// action replaced a list grown by "Load more" with only its last page.
    private async Task RefreshLoadedAsync()
    {
        if (page <= 1) { await LoadPage(1, refresh: true); return; }
        var gen = _listGen;
        try
        {
            var q = string.IsNullOrWhiteSpace(search) ? null : search;
            var fresh = new List<MailSummary>();
            var total = 0;
            string? cursor = null;
            for (var p = 1; p <= page; p++)
            {
                var res = await MailSvc.GetFolderAsync(activeFolder, p, pageSize, q, StarredParam, UnreadParam, labelFilter, advDateFrom, advDateTo, advHasAttachment ? true : null, tag: tagFilter);
                if (res is null || gen != _listGen) return;
                total = res.TotalCount;
                cursor = res.NextCursor;
                var seen = fresh.Select(x => x.Id).ToHashSet();
                fresh.AddRange((res.Items ?? []).Where(i => seen.Add(i.Id)));
                if (fresh.Count >= total) break;
            }
            Items = WithOpened(fresh, ref total);
            pageTotal = total;
            nextCursor = cursor;
            selected.IntersectWith(Items.Select(i => i.Id));
            lastSyncedTime = DateTime.Now.ToString("HH:mm");
            UpdateHeader();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Toasts.Show(ex.Message, ToastKind.Error); }
        StateHasChanged();
        await JS.InvokeVoidAsync("ipop.icons");
    }

    /// refresh = the same list again (not another folder, tab or filter): the mail that is open may stay on it.
    private async Task LoadPage(int p, bool append = false, bool refresh = false)
    {
        var gen = append ? _listGen : ++_listGen;
        if (!append) loading = true;
        if (!append && ListCacheKey(p) is { } ck && Cache.Peek<MailPaged<MailSummary>>(ck) is { } cached)
        {
            Items = cached.Items.ToList();
            pageTotal = cached.TotalCount;
            nextCursor = cached.NextCursor;
        }
        StateHasChanged();
        try
        {
            var folderAtStart = activeFolder;
            var searchAtStart = search;
            var q = string.IsNullOrWhiteSpace(search) ? null : search;

            var res = await MailSvc.GetFolderAsync(activeFolder, p, pageSize, q, StarredParam, UnreadParam, labelFilter, advDateFrom, advDateTo, advHasAttachment ? true : null,
                after: append ? nextCursor : null, tag: tagFilter);
            if (gen != _listGen || folderAtStart != activeFolder || searchAtStart != search) return;
            // Unreachable API: keep what is on screen (the shell shows the "couldn't load" bar).
            if (res is null) return;
            if (!append && ListCacheKey(p) is { } key) Cache.Put(key, res);

            var fetched = res.Items?.ToList() ?? [];
            pageTotal = res.TotalCount;
            nextCursor = res.NextCursor;
            page = p;

            if (append)
            {
                var existingIds = Items.Select(x => x.Id).ToHashSet();
                foreach (var item in fetched)
                {
                    if (existingIds.Add(item.Id))
                    {
                        Items.Add(item);
                    }
                }
            }
            else
            {
                var total = pageTotal;
                Items = refresh ? WithOpened(fetched, ref total) : fetched;
                pageTotal = total;
                // Ids no longer listed must not ride along into the next bulk action.
                selected.IntersectWith(Items.Select(i => i.Id));
            }

            lastSyncedTime = DateTime.Now.ToString("HH:mm");
            UpdateHeader();
        }
        catch (Exception ex) { Toasts.Show(ex.Message, ToastKind.Error); }
        finally
        {
            // Only the newest load ends the spinner: an older one finishing first used to clear
            // `loading` while the current one was still running.
            if (gen == _listGen) loading = false;
            StateHasChanged();
            await JS.InvokeVoidAsync("ipop.icons");
        }
    }

    private async Task LoadMore()
    {
        if (loadingMore || !HasMore) return;
        loadingMore = true;
        try
        {
            await LoadPage(page + 1, append: true);
        }
        finally
        {
            loadingMore = false;
        }
    }
}
