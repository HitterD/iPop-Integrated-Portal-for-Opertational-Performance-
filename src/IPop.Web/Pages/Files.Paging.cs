// Files page — a folder arrives page by page (audit item 62, F-1 client side) and is remembered across reloads (F-2).
//
// Part of the Files partial class. The first 500 entries render as soon as they arrive; the rest are appended to the same
// list in the background, so a 5,000-entry folder shows rows after one small answer instead of after the whole folder.
// Rows are drawn by a virtualised list (FilesList), so a 5,000-entry folder only ever renders what is on screen. _Imports.razor only reaches .razor files.
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    /// The first page is small so rows appear at once; later pages grow, so a big folder is a few redraws and not ten
    /// (each redraw diffs every row on screen). The API caches each page for a few seconds.
    private const int PageSize = 500;
    private static int NextPageSize(int offset) => offset < 2000 ? 1500 : 3000;

    /// Counts folder loads: a load that is no longer the latest stops appending (a newer Reload owns the list).
    private int _loadGen;

    /// More pages of the current folder are still arriving in the background (the header spinner stays on).
    private bool _paging;

    /// True once the sign-in list of the page (GET /api/files/credentials) has been read. Until then a folder open asks
    /// for its own site's credential once; afterwards it reads the list the page already holds (F-4).
    private bool siteCredsLoaded;

    /// "server:path" of the folder whose entries <see cref="items"/> holds (null at a site's share list).
    private string? _itemsFor;

    private sealed record PageResult(List<SynoItemDto>? Items, int NextOffset, bool HasMore, int Status, int Total = 0);

    private async Task<PageResult> FetchPageAsync(string srv, string path, int offset, bool fresh)
    {
        var limit = offset == 0 ? PageSize : NextPageSize(offset);
        var url = $"/api/files/page?server={srv}&path={Uri.EscapeDataString(path)}&offset={offset}&limit={limit}{(fresh ? "&fresh=true" : "")}";
        var r = await Auth.GetResultAsync(url, FilePageJson.Default.FilePageDto);
        return r is { IsOk: true, Value.Items: { } items } ? new PageResult(items, r.Value.NextOffset, r.Value.HasMore, 200, r.Value.Total) : new PageResult(null, 0, false, (int)(r.Code ?? 0));
    }

    /// The whole folder, page by page, for callers that swap the list in one go (live refresh, revalidation).
    private async Task<(List<SynoItemDto>? Items, int Status)> FetchAllPagesAsync(string srv, string path, bool fresh, Func<bool> superseded)
    {
        var all = new FolderAccumulator();
        var next = 0;
        for (var more = true; more;)
        {
            var page = await FetchPageAsync(srv, path, next, fresh);
            if (superseded()) return (null, 0);
            if (page.Items is null) return (null, page.Status);
            all.Add(page.Items);
            next = page.NextOffset;
            more = page.HasMore;
        }
        return (all.Items, 200);
    }

    private enum FolderLoad { Done, Superseded, Failed }

    /// <summary>
    /// Applies the first page and hands the rest to <see cref="ContinueFolderAsync"/>. With nothing on screen yet the rows appear
    /// at once and grow page by page; with a cached listing on screen the fresh one replaces it only when it differs
    /// (same scroll position, same selection), once it is complete.
    /// </summary>
    private async Task<FolderLoad> LoadFolderAsync(Task<PageResult> firstTask, string srv, string path, bool hasCachedData, bool fresh, Func<bool> superseded)
    {
        var first = await firstTask;
        if (superseded()) return FolderLoad.Superseded;
        if (first.Items is null) return FolderLoad.Failed;

        var acc = new FolderAccumulator();
        acc.Add(first.Items);
        var progressive = !hasCachedData;
        if (progressive)
        {
            _fillGen++;
            items = [.. acc.Items];
            staleRows = false;
            loading = false;
        }
        if (first.HasMore)
        {
            isRevalidating = true;
            _paging = true;
            _ = ContinueFolderAsync(acc, first.NextOffset, first.Total, srv, path, progressive, fresh, superseded);
        }
        else FinishFolder(acc.Items, srv, path, progressive);
        return FolderLoad.Done;
    }

    private async Task ContinueFolderAsync(FolderAccumulator acc, int next, int total, string srv, string path, bool progressive, bool fresh, Func<bool> superseded)
    {
        var drifted = false;
        try
        {
            if (progressive) { await InvokeAsync(StateHasChanged); await JS.InvokeVoidAsync("ipop.icons"); }
            for (var more = true; more;)
            {
                var page = await FetchPageAsync(srv, path, next, fresh);
                if (superseded()) return;
                if (page.Items is null)
                {
                    Toasts.Show("Part of this folder could not be loaded. Refresh to try again.", ToastKind.Info);
                    return;
                }
                acc.Add(page.Items);
                next = page.NextOffset;
                more = page.HasMore;
                // The folder changed while it was being read (offsets shifted, so an entry may be missing or repeated).
                if (page.Total != total) { drifted = true; total = page.Total; }
                if (progressive)
                {
                    _fillGen++;
                    items = [.. acc.Items];
                    await InvokeAsync(StateHasChanged);
                    await JS.InvokeVoidAsync("ipop.icons");
                }
            }
            FinishFolder(acc.Items, srv, path, progressive);
            // Re-list once, quietly: the swap only happens when the fresh list differs from what is shown.
            if (drifted && !superseded()) { _liveAfterPaging = true; _liveFresh = true; }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or ObjectDisposedException) { /* page closed meanwhile */ }
        finally
        {
            if (!superseded())
            {
                _paging = false;
                isRevalidating = false;
                if (_liveAfterPaging) { _liveAfterPaging = false; QueueLiveReload(); }
                await InvokeAsync(StateHasChanged);
                try { await JS.InvokeVoidAsync("ipop.icons"); } catch (Exception ex) when (ex is JSException or JSDisconnectedException) { }
            }
        }
    }

    /// The folder is complete: show it (when it differs from what was shown), and remember it, in memory and in the browser.
    private void FinishFolder(List<SynoItemDto> acc, string srv, string path, bool progressive)
    {
        // A remembered listing may still be filling in: compare against the whole of it, not the part drawn so far.
        var shown = _filling && _fillTarget is not null ? _fillTarget : items;
        var changed = progressive || FileState.Etag(acc) != FileState.Etag(shown);
        if (changed) { _fillGen++; _filling = false; items = acc; staleRows = false; }
        FileStateService.SetCachedItems(srv, path, acc);
        if (changed) _ = FileStateService.SavePersistedAsync(JS, srv, path, acc);
    }

    // A remembered listing (memory or the browser's IndexedDB) of a big folder is drawn in chunks: the first 500 rows at
    // once, the rest over the next frames. Drawing 5,000 rows in one go held the page for about a second.
    private const int FirstChunk = 500, NextChunk = 1500;
    private int _fillGen;
    private bool _filling;
    private List<SynoItemDto>? _fillTarget;

    /// <summary>Sets <see cref="items"/> to the first chunk of <paramref name="list"/> and keeps adding the rest in the background.</summary>
    private void ShowRemembered(List<SynoItemDto> list, Func<bool> superseded)
    {
        var gen = ++_fillGen;
        list = FolderAccumulator.Dedupe(list);   // a listing saved by an older build may hold a path twice
        staleRows = false;
        if (list.Count <= FirstChunk) { _filling = false; _fillTarget = null; items = list; return; }
        items = list.GetRange(0, FirstChunk);
        _filling = true;
        _fillTarget = list;
        _ = FillAsync(list, gen, superseded);
    }

    private async Task FillAsync(List<SynoItemDto> list, int gen, Func<bool> superseded)
    {
        try
        {
            for (var n = FirstChunk; n < list.Count;)
            {
                await Task.Delay(40);   // lets the browser paint what is already there
                if (gen != _fillGen || superseded()) return;
                n = Math.Min(list.Count, n + NextChunk);
                items = n == list.Count ? list : list.GetRange(0, n);
                await InvokeAsync(StateHasChanged);
                await JS.InvokeVoidAsync("ipop.icons");
            }
            if (gen == _fillGen) { _filling = false; _fillTarget = null; }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or ObjectDisposedException) { /* page closed meanwhile */ }
    }

    /// Opening a folder with a stored sign-in the page already knows to be unusable needs no request at all.
    private CredentialStatusDto? KnownCredential(string srv) =>
        siteCredsLoaded ? siteCreds.GetValueOrDefault(srv) ?? new CredentialStatusDto(false, false, null, srv) : null;

    /// After a failed load: the stored sign-in may have just been refused (the API marks it invalid). Re-read the list
    /// the page holds so the page asks for a sign-in instead of showing a bare error (F-4 replaces the per-open check).
    private async Task RefreshCredentialAfterFailureAsync(string srv)
    {
        await LoadSiteCredentials();
        if (srv != server) return;
        var c = siteCreds.GetValueOrDefault(srv);
        if (c is null || c.IsInvalid) { credential = c; needsCredential = true; }
    }
}
