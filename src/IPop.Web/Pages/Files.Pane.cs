// Files page: the Finder-style preview pane (audit item 62, U-4), the optional columns (U-3), the site status popover
// (U-1) and the "old listing stays while the next one loads" state (U-9).
//
// The pane is on by default on wide screens and remembers being closed. It shows a first page (image, PDF, Office page
// rendered by the server, or the first sheet in the fixed ExcelViewer in compact mode), the metadata and the actions.
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are restated in each part.
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    private const string PaneKey = "ipop.files.pane", ColumnsKey = "ipop.files.columns";
    /// Bigger files are not fetched just to draw a thumbnail.
    private const long MaxPaneSheet = 5L * 1024 * 1024;

    private bool showPane, colOwner, colCreated;
    private FileRow? paneRow;
    private string? thumbKey, thumbUrl, thumbKind;
    private byte[]? thumbSheet;
    private bool thumbLoading;
    private CancellationTokenSource? thumbCts;

    /// <summary>The listing on screen belongs to the folder that was open before: shown dimmed until the new one arrives.</summary>
    private bool staleRows;

    /// <summary>Site whose status popover is open, and where its dot sits on screen.</summary>
    private string? statusPop;
    private double[] statusAt = [0, 0, 0, 0];

    private int gridCols = 1;

    private async Task LoadViewPrefsAsync()
    {
        try
        {
            var pane = await JS.InvokeAsync<string?>("localStorage.getItem", PaneKey);
            showPane = pane is null ? await JS.InvokeAsync<double>("ipop.viewportWidth") >= 1280 : pane == "on";
            var cols = await JS.InvokeAsync<string?>("localStorage.getItem", ColumnsKey) ?? "";
            colOwner = cols.Contains("owner");
            colCreated = cols.Contains("created");
        }
        catch (JSException) { }
    }

    private async Task TogglePane()
    {
        showPane = !showPane;
        try { await JS.InvokeVoidAsync("localStorage.setItem", PaneKey, showPane ? "on" : "off"); } catch (JSException) { }
        if (showPane) PaneFor(paneRow ?? VisibleRows().FirstOrDefault(r => r.Key == focusKey));
        StateHasChanged();
    }

    private async Task SetColumn(string col, bool on)
    {
        if (col == "owner") colOwner = on; else colCreated = on;
        var value = string.Join(",", new[] { colOwner ? "owner" : null, colCreated ? "created" : null }.Where(x => x is not null));
        try { await JS.InvokeVoidAsync("localStorage.setItem", ColumnsKey, value); } catch (JSException) { }
        StateHasChanged();
    }

    private async Task ResetColumnWidths()
    {
        if (fx is not null) try { await fx.InvokeVoidAsync("resetWidths"); } catch (JSException) { }
    }

    private FileColumns Columns => new(Where: ShowLocation || isRecycleBin, Kind: !ShowLocation && !isRecycleBin, colOwner, colCreated);

    [JSInvokable]
    public void SetGridCols(int cols)
    {
        if (cols < 1 || cols == gridCols) return;
        gridCols = cols;
        StateHasChanged();
    }

    // ── Pane content ───────────────────────────────────────────────────────────

    /// <summary>The pane follows the focused row; the first page loads a moment later, so arrowing through a folder stays quick.</summary>
    private void PaneFor(FileRow? r)
    {
        paneRow = r;
        infoItem = r?.Item;
        infoSite = r?.Server;
        if (!showPane || Phone.IsPhone) return;
        var key = r is null || r.Item.IsDir ? null : r.Key + "@" + r.Item.Mtime;
        if (key == thumbKey) return;
        thumbCts?.Cancel();
        thumbKey = key; thumbUrl = null; thumbKind = null; thumbSheet = null;
        thumbLoading = r is not null && !r.Item.IsDir && ThumbKindFor(r.Item) == "image";
        if (key is null || r is null) return;
        var cts = thumbCts = new CancellationTokenSource();
        _ = LoadThumbAsync(r, cts.Token);
    }

    /// <summary>
    /// What the pane may draw by itself on a mere selection: DSM's small thumbnail of a picture or a PDF ("image", a "thumb"
    /// ticket: never the file, no audit row; the type icon when the NAS has none). A workbook ("sheet") or an Office
    /// document ("office") gets a "Show first sheet/page" button: that is a real preview, audited like Quick Look.
    /// </summary>
    private static string? ThumbKindFor(SynoItemDto it) => FileKinds.Kind(it.Name) switch
    {
        "image" or "pdf" when GetFileExt(it.Name) != ".svg" => "image",
        _ when GetFileExt(it.Name) is ".docx" or ".doc" or ".rtf" or ".odt" or ".pptx" => "office",
        _ when GetFileExt(it.Name) is ".xlsx" or ".csv" && it.Size <= MaxPaneSheet => "sheet",
        _ => null,
    };

    /// <summary>The pane offers a button for this item's first page (a workbook or an Office document).</summary>
    private string? ThumbOffer => paneRow is { Item.IsDir: false } r && thumbKind is null && !thumbLoading
        && ThumbKindFor(r.Item) is "sheet" or "office" ? ThumbKindFor(r.Item) : null;

    private async Task LoadThumbAsync(FileRow r, CancellationToken ct)
    {
        var it = r.Item;
        try
        {
            await Task.Delay(250, ct);
            if (ThumbKindFor(it) != "image") return;
            var link = await FileLinks.GetAsync(Auth, Http, r.Server, it.Path, FileLinks.Thumb, it.Size, it.Mtime, ct);
            if (ct.IsCancellationRequested || link.Url is null) return;
            thumbUrl = link.Url;
            thumbKind = "image";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is HttpRequestException or JSException) { }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                thumbLoading = false;
                await InvokeAsync(StateHasChanged);
            }
        }
    }

    /// <summary>The NAS had no thumbnail for this picture or PDF (or it failed to load): show the type icon.</summary>
    private void OnThumbError()
    {
        if (thumbKind != "image") return;
        thumbKind = null;
        thumbUrl = null;
        StateHasChanged();
    }

    /// <summary>
    /// "Show first sheet / page" in the pane: a real preview, fetched and audited exactly like Quick Look (the workbook
    /// through /api/files/download, an Office document through the converted "preview" ticket).
    /// </summary>
    private async Task ShowPanePageAsync()
    {
        if (paneRow is not { } r) return;
        var kind = ThumbKindFor(r.Item);
        if (kind is not ("sheet" or "office")) return;
        thumbCts?.Cancel();
        var cts = thumbCts = new CancellationTokenSource();
        var ct = cts.Token;
        thumbLoading = true;
        StateHasChanged();
        try
        {
            if (kind == "sheet")
            {
                var res = await Auth.SendAsync(HttpMethod.Get, $"/api/files/download?server={r.Server}&path={Uri.EscapeDataString(r.Item.Path)}&mtime={r.Item.Mtime}&size={r.Item.Size}", null, ct);
                if (ct.IsCancellationRequested) return;
                if (!res.IsSuccessStatusCode) { Toasts.Show("Couldn't show this sheet.", ToastKind.Error); return; }
                thumbSheet = await res.Content.ReadAsByteArrayAsync(ct);
                if (ct.IsCancellationRequested) return;
                thumbKind = "sheet";
            }
            else
            {
                var link = await FileLinks.GetAsync(Auth, Http, r.Server, r.Item.Path, FileLinks.Preview, r.Item.Size, r.Item.Mtime, ct);
                if (ct.IsCancellationRequested) return;
                if (link.Url is null) { Toasts.Show(link.Message ?? "Couldn't show this page.", ToastKind.Error); return; }
                thumbUrl = link.Url + "#toolbar=0&navpanes=0&scrollbar=0&view=Fit";
                thumbKind = "pdf";
            }
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { Toasts.Show("Couldn't show this page.", ToastKind.Error); }
        finally
        {
            if (!ct.IsCancellationRequested) { thumbLoading = false; StateHasChanged(); }
        }
    }

    /// <summary>Selected rows on screen, for the pane's "3 items" summary.</summary>
    private List<FileRow> SelectedRows() => selectedPaths.Count < 2 ? [] : VisibleRows().Where(IsSelected).ToList();

    /// <summary>
    /// "Open full view": ONLYOFFICE read-only. A new tab on the desktop; on the phone it stays inside the app (owner's decision).
    /// </summary>
    private async Task OpenFullView(SynoItemDto it)
    {
        TouchRecent(it);
        if (Phone.IsPhone) { Nav.NavigateTo(GetFullViewUrl(it)); return; }
        await JS.InvokeVoidAsync("open", GetFullViewUrl(it), "_blank");
    }

    private async Task PaneAction(string what)
    {
        var r = paneRow;
        switch (what)
        {
            case "zip": await DownloadSelectedZip(); return;
            case "move": OpenMoveCopySelected(); return;
        }
        if (r is null) return;
        var local = r.Server == server && !isStarredView && !isRecentView;
        switch (what)
        {
            case "quicklook": await QuickLook(r); break;
            case "open": await OpenRow(r); break;
            case "fullview": await OpenFullView(r.Item); break;
            case "edit": TouchRecent(r.Item); await JS.InvokeVoidAsync("open", GetEditorUrl(r.Item), "_blank"); break;
            case "download": if (local) await Download(r.Item); else await Reveal(r, open: false); break;
            case "share": await OpenShareModal(r.Item); break;
            case "star": await ToggleStar(r); break;
            case "copypath": await CopyText(r.Item.Path, "Path copied"); break;
            case "restore": await RestoreSingle(r.Item); break;
        }
    }

    /// "sja › SJA SPJ › KPI ICT › 2026": the folder an item is in (for the Recycle Bin, the folder it came from).
    /// The list's Where column and the pane both show it; the list puts the site beside it in bold.
    private string FolderOf(FileRow r) => isRecycleBin ? OriginalLocation(r.Item.Path) : Pretty(ParentOf(r.Item.Path));


    // ── Scroll per folder (Back / Forward / Up restore it) ──────────────────────

    private string? _shownKey;
    private bool _restoreScroll;

    private string ScrollKey => isStarredView ? "starred" : isRecentView ? "recent" : (isRecycleBin ? "bin:" : "") + server + ":" + currentPath;

    /// <summary>Once the new folder's rows are on screen, tell files.js: it keeps each folder's scroll position.</summary>
    private async Task SyncScrollAsync()
    {
        if (fx is null || Phone.IsPhone || staleRows || (loading && items.Count == 0 && !IsRoot)) return;
        var key = ScrollKey;
        if (key == _shownKey) return;
        _shownKey = key;
        var restore = _restoreScroll;
        _restoreScroll = false;
        try { await fx.InvokeVoidAsync("folderShown", key, restore); } catch (JSException) { }
    }

    // ── Site status popover (U-1) ──────────────────────────────────────────────

    private async Task OpenStatusPop(string site)
    {
        if (statusPop == site) { statusPop = null; return; }
        if (fx is not null)
            try { statusAt = await fx.InvokeAsync<double[]>("statusRect", site); } catch (JSException) { }
        statusPop = site;
        StateHasChanged();
        if (fx is not null) try { await fx.InvokeVoidAsync("focusPopover"); } catch (JSException) { }
    }

    private async Task StatusAction(string kind)
    {
        var site = statusPop;
        statusPop = null;
        if (site is null) return;
        if (kind == "open") { await GoTo(site, "/"); return; }
        await SiteActionAsync(kind, site);
    }
}
