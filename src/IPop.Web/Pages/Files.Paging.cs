// Files page — a folder arrives page by page (audit item 62, F-1 client side) and is remembered across reloads (F-2).
//
// Part of the Files partial class. The first 500 entries render as soon as they arrive; the rest are appended to the same
// list in the background, so a 5,000-entry folder shows rows after one small answer instead of after the whole folder.
// Row markup is untouched (virtualisation comes with the row redesign). _Imports.razor only reaches .razor files.
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    /// Entries per request. DSM answers this many quickly; the API caches each page for a few seconds.
    private const int PageSize = 500;

    /// Counts folder loads: a load that is no longer the latest stops appending (a newer Reload owns the list).
    private int _loadGen;

    /// More pages of the current folder are still arriving in the background (the header spinner stays on).
    private bool _paging;

    /// True once the sign-in list of the page (GET /api/files/credentials) has been read. Until then a folder open asks
    /// for its own site's credential once; afterwards it reads the list the page already holds (F-4).
    private bool siteCredsLoaded;

    private sealed record PageResult(List<SynoItemDto>? Items, int NextOffset, bool HasMore, int Status);

    private async Task<PageResult> FetchPageAsync(string srv, string path, int offset, bool fresh)
    {
        var url = $"/api/files/page?server={srv}&path={Uri.EscapeDataString(path)}&offset={offset}&limit={PageSize}{(fresh ? "&fresh=1" : "")}";
        var r = await Auth.GetResultAsync(url, FilePageJson.Default.FilePageDto);
        return r is { IsOk: true, Value.Items: { } items } ? new PageResult(items, r.Value.NextOffset, r.Value.HasMore, 200) : new PageResult(null, 0, false, (int)(r.Code ?? 0));
    }

    /// The whole folder, page by page, for callers that swap the list in one go (live refresh, revalidation).
    private async Task<(List<SynoItemDto>? Items, int Status)> FetchAllPagesAsync(string srv, string path, bool fresh, Func<bool> superseded)
    {
        var all = new List<SynoItemDto>();
        var next = 0;
        for (var more = true; more;)
        {
            var page = await FetchPageAsync(srv, path, next, fresh);
            if (superseded()) return (null, 0);
            if (page.Items is null) return (null, page.Status);
            all.AddRange(page.Items);
            next = page.NextOffset;
            more = page.HasMore;
        }
        return (all, 200);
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

        var acc = new List<SynoItemDto>(first.Items);
        var progressive = !hasCachedData;
        if (progressive)
        {
            items = [.. acc];
            loading = false;
        }
        if (first.HasMore)
        {
            isRevalidating = true;
            _paging = true;
            _ = ContinueFolderAsync(acc, first.NextOffset, srv, path, progressive, fresh, superseded);
        }
        else FinishFolder(acc, srv, path, progressive);
        return FolderLoad.Done;
    }

    private async Task ContinueFolderAsync(List<SynoItemDto> acc, int next, string srv, string path, bool progressive, bool fresh, Func<bool> superseded)
    {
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
                acc.AddRange(page.Items);
                next = page.NextOffset;
                more = page.HasMore;
                if (progressive)
                {
                    items = [.. acc];
                    await InvokeAsync(StateHasChanged);
                    await JS.InvokeVoidAsync("ipop.icons");
                }
            }
            FinishFolder(acc, srv, path, progressive);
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
        var changed = progressive || FileState.Etag(acc) != FileState.Etag(items);
        if (changed) items = acc;
        FileStateService.SetCachedItems(srv, path, acc);
        if (changed) _ = FileStateService.SavePersistedAsync(JS, srv, path, acc);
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
