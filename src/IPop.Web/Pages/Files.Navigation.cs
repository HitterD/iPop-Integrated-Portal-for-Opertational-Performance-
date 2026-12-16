// Files page — loading a folder, server switching, back/forward/up history.
//
// Part of the Files partial class. The class was split by responsibility out of a single
// ~1,300-line @code block; members were moved verbatim, never renamed or re-scoped.
// _Imports.razor only reaches .razor files, so usings are restated in each part.
using System.Net.Http.Json;
using IPop.Application.Files;
using IPop.Web.Components;
using IPop.Web.Layout;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    private async Task SwitchServer(string id)
    {
        server = id; credServer = id; currentPath = "/"; search = "";
        shares = null;
        items = [];
        FileStateService.CurrentServer = id;
        FileStateService.CurrentPath = "/";
        backStack.Clear(); forwardStack.Clear();
        FileStateService.BackStack.Clear(); FileStateService.ForwardStack.Clear();
        _ = FileStateService.SaveLastSeenAsync(JS);
        await Reload(bypassCache: true);
    }

    private async Task Reload(bool bypassCache = false)
    {
        // ipop-42: navigation paths fire-and-forget Reload after mutating currentPath.
        // Capture at start and compare after EVERY await — a superseded continuation
        // must write nothing, or the listing can show folder A while currentPath is B
        // (and OnUpload then posts files into B while the user is looking at A).
        // The load counter also retires an older Reload of the SAME folder (refresh while paging).
        var pathAtStart = currentPath;
        var serverAtStart = server;
        var gen = ++_loadGen;
        _paging = false;
        _fillGen++; _filling = false;   // a listing still being drawn for the previous folder stops
        bool Superseded() => _disposed || pathAtStart != currentPath || serverAtStart != server || gen != _loadGen;
        loadError = null;
        loadErrorDetail = null;
        if (_itemsFor != serverAtStart + ":" + pathAtStart) PaneFor(null);
        // Remember where the folder on screen was scrolled to before anything redraws (WASM interop runs at once).
        if (fx is not null && _shownKey is not null && _shownKey != ScrollKey) { _ = fx.InvokeVoidAsync("folderLeaving"); }   // another folder: the pane shows nothing until something is picked

        bool hasCachedData = false;
        // Selalu pastikan shares di-resolve dari cache terlebih dahulu
        if (shares is null && FileStateService.TryGetCachedShares(server, out var shCache))
        {
            shares = shCache;
        }

        // The site root lists shares; the Recycle Bin at "/" is a real listing (every share's bin).
        var sharesOnly = currentPath == "/" && !isRecycleBin;
        var pagedFolder = !sharesOnly && !isRecycleBin;
        if (!bypassCache)
        {
            if (sharesOnly)
            {
                if (shares is not null)
                {
                    hasCachedData = true;
                }
            }
            else
            {
                if (FileStateService.TryGetCachedItems(server, currentPath, out var iCached))
                {
                    ShowRemembered(iCached, Superseded);
                    hasCachedData = true;
                }
            }
        }

        // Not in memory (a reload, a new tab): the copy kept in the browser answers while the network catches up (F-2).
        var persistedTask = !bypassCache && pagedFolder && !hasCachedData
            ? FileStateService.LoadPersistedAsync(JS, server, currentPath) : null;

        if (hasCachedData)
        {
            loading = false;
            isRevalidating = true;
            StateHasChanged();
        }
        else
        {
            loading = true;
            // U-9: the listing that was on screen stays (dimmed, inert) until the first rows of the new folder arrive.
            if (!sharesOnly)
            {
                if (!isRecycleBin && items.Count > 0 && _itemsFor is { } shown && shown.StartsWith(server + ":") && shown != server + ":" + currentPath) staleRows = true;
                else items = [];
            }
        }

        try
        {
            // The sign-in the page already holds says whether this site can be listed at all (F-4); only before that list
            // has loaded does a folder open ask for it. The listing goes out together with it: awaiting the credential
            // first put a whole round trip in front of every folder open, and a missing credential makes the
            // listing 401, which the credential result below explains.
            var known = KnownCredential(server);
            if (known is { HasCredential: false } or { IsInvalid: true })
            {
                credential = known;
                UpdateSiteSubtitle();
                needsCredential = true;
                return;
            }
            var credTask = known is null ? Auth.GetAsync<CredentialStatusDto>($"/api/files/credential?server={server}") : null;

            Task<List<string>?>? sharesTask = null;
            if (shares is null)
            {
                sharesTask = Auth.GetAsync<List<string>>($"/api/files/shares?server={server}");
            }

            Task<PageResult>? firstPage = null;
            Task<List<SynoItemDto>?>? recycleTask = null;
            if (isRecycleBin)
            {
                recycleTask = Auth.GetAsync<List<SynoItemDto>>($"/api/files/recycle?server={server}&path={Uri.EscapeDataString(currentPath)}");
            }
            else if (!sharesOnly)
            {
                firstPage = FetchPageAsync(server, currentPath, 0, bypassCache);
            }

            if (persistedTask is not null)
            {
                var saved = await persistedTask;
                if (Superseded()) return;
                if (saved is not null && firstPage is { IsCompleted: false })
                {
                    ShowRemembered(saved.Items, Superseded);
                    hasCachedData = true;
                    loading = false;
                    isRevalidating = true;
                    StateHasChanged();
                    await JS.InvokeVoidAsync("ipop.icons");
                }
            }

            if (credTask is not null)
            {
                var cred = await credTask;
                if (Superseded()) return;
                credential = cred;
                if (cred is not null && cred.Server is { } cs) siteCreds[cs] = cred;
                UpdateSiteSubtitle();   // from the live status, not the stored row (BIGIS #55 F)
                if (cred is null || !cred.HasCredential) { needsCredential = true; return; }
                if (cred.IsInvalid) { needsCredential = true; return; }   // no auto-open: the page shows the cause
            }
            else
            {
                credential = known;
                UpdateSiteSubtitle();
            }
            needsCredential = false;

            // Volume usage barely moves: once per server, not on every folder click.
            if (storageInfo?.Server != server)
            {
                var storageServer = server;
                _ = Auth.GetAsync<SynoStorageInfo>($"/api/files/storage?server={storageServer}").ContinueWith(t => {
                    if (t.IsCompletedSuccessfully && t.Result is not null && storageServer == server) { storageInfo = t.Result; _ = InvokeAsync(StateHasChanged); }
                });
            }

            // Rows first: the share list (sidebar) never holds the folder back.
            if (firstPage is not null)
            {
                var outcome = await LoadFolderAsync(firstPage, serverAtStart, pathAtStart, hasCachedData, bypassCache, Superseded);
                if (outcome == FolderLoad.Superseded) return;
                if (outcome == FolderLoad.Failed && !hasCachedData)
                {
                    loadError = "Could not load folder.";
                    loadErrorDetail = await RecordSiteFailureAsync(server);
                    await RefreshCredentialAfterFailureAsync(serverAtStart);
                }
            }

            if (sharesTask is not null)
            {
                var s = await sharesTask;
                if (Superseded()) return;
                if (s is not null)
                {
                    shares = s;
                    FileStateService.SetCachedShares(server, s);
                }
                else if (shares is null) loadErrorDetail = await RecordSiteFailureAsync(server);
            }

            if (sharesOnly)
            {
                if (shares is null)
                {
                    if (!hasCachedData) loadError = "Could not reach the NAS.";
                }
            }
            else if (recycleTask is not null)
            {
                var list = await recycleTask;
                if (Superseded()) return; // superseded
                if (list is null)
                {
                    if (!hasCachedData) { loadError = "Could not load folder."; loadErrorDetail = await RecordSiteFailureAsync(server); }
                }
                else
                {
                    items = list;
                    staleRows = false;
                }
            }

            FileStateService.CurrentServer = server;
            FileStateService.CurrentPath = currentPath;
            FileStateService.BackStack = backStack.ToList();
            FileStateService.ForwardStack = forwardStack.ToList();
            _ = FileStateService.SaveLastSeenAsync(JS);
        }
        finally
        {
            // ipop-46 + ipop-42: guarantee the spinner clears on a throw, but a SUPERSEDED
            // continuation still writes nothing — the newer Reload owns `loading` now.
            // Pages still arriving keep the spinner on: the background append clears it when the folder is complete.
            if (!Superseded())
            {
                if (staleRows) { staleRows = false; items = []; }   // nothing came for the new folder: never show the old one as if it were
                _itemsFor = sharesOnly ? null : server + ":" + currentPath;
                loading = false;
                if (!_paging) isRevalidating = false;
                StateHasChanged();
                await JS.InvokeVoidAsync("ipop.icons");
            }
        }
    }

    // Push the current path onto the back stack before navigating somewhere
    // new; forward gets cleared (a new branch invalidates the forward history).
    private void PushHistory()
    {
        if (backStack.Count == 0 || backStack[^1] != currentPath) backStack.Add(currentPath);
        forwardStack.Clear();
        FileStateService.BackStack = backStack.ToList();
        FileStateService.ForwardStack = forwardStack.ToList();
    }

    private void Enter(string share) { isRecycleBin = false; isStarredView = false; PushHistory(); currentPath = share; _ = Reload(); }
    private Task OnItemClick(SynoItemDto it)
    {
        if (it.IsDir) { PushHistory(); currentPath = it.Path; return Reload(); }
        TouchRecent(it);
        if (IsPreviewable(it.Name)) return Preview(it);
        return Download(it);
    }
    private void GoUp()
    {
        PushHistory();
        var p = currentPath.TrimEnd('/');
        var idx = p.LastIndexOf('/');
        currentPath = idx <= 0 ? "/" : p[..idx];
        // Up lands on the folder you came out of, where the list was left (like Finder).
        focusKey = anchorKey = server + ":" + p;
        selectedPaths = [p];
        _restoreScroll = true;
        _ = Reload();
    }
    private async Task Navigate(string path)
    {
        if (path == currentPath) return; // clicking the current crumb is a no-op
        PushHistory(); currentPath = path; await Reload();
    }
    private void GoBack()
    {
        if (backStack.Count == 0) return;
        _restoreScroll = true;
        forwardStack.Add(currentPath);
        currentPath = backStack[^1];
        backStack.RemoveAt(backStack.Count - 1);
        FileStateService.BackStack = backStack.ToList();
        FileStateService.ForwardStack = forwardStack.ToList();
        FileStateService.CurrentPath = currentPath;
        _ = FileStateService.SaveLastSeenAsync(JS);
        _ = Reload();
    }
    private void GoForward()
    {
        if (forwardStack.Count == 0) return;
        _restoreScroll = true;
        backStack.Add(currentPath);
        currentPath = forwardStack[^1];
        forwardStack.RemoveAt(forwardStack.Count - 1);
        FileStateService.BackStack = backStack.ToList();
        FileStateService.ForwardStack = forwardStack.ToList();
        FileStateService.CurrentPath = currentPath;
        _ = FileStateService.SaveLastSeenAsync(JS);
        _ = Reload();
    }
}
