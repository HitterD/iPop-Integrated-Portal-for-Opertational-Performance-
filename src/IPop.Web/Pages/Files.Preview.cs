// Files page — preview, open in Explorer, print, download and upload.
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
    // .xls joins the sheet viewer once the API has converted it to .xlsx (previewSheetBytes set); otherwise it stays on SheetJS.
    private bool isSheetPreview => previewItem is not null && (IsSheetPreviewable(previewItem.Name) || (GetFileExt(previewItem.Name) == ".xls" && previewSheetBytes is not null));

    private async Task Preview(SynoItemDto it)
    {
        previewItem = it;
        previewError = null;
        previewUrl = null;
        previewMime = GetMimeType(it.Name);
        previewLoading = true;
        previewSheetBytes = null;
        showPreview = true;
        mMenuPath = null;
        StateHasChanged();
        // #40: in icon view a photo grows out of the tile it was opened from.
        if (gridView && fx is not null && previewMime?.StartsWith("image/") == true)
            try { await fx.InvokeVoidAsync("zoomPreview", server + ":" + it.Path); } catch (JSException) { }
        mRef ??= DotNetObjectReference.Create(this);
        try { mPreviewPushed = await JS.InvokeAsync<bool>("ipop.mobile.pushDetail", mRef, nameof(CloseMobilePreview)); } catch (JSException) { }
        // Phone Office previews use the existing permission-checked ONLYOFFICE editor route.
        if (Phone.IsPhone && IsCoAuthorable(it.Name))
        {
            previewLoading = false;
            return;
        }
        if (IsVideoPreviewable(it.Name))
        {
            // Streamed: the player seeks with Range; Download stays in the toolbar. The NAS file is copied to the
            // server once first ("Loading preview…" until then); size + mtime make a replaced file fetch again.
            try
            {
                var url = await Media.FileAsync(server, it.Path, it.Size, it.Mtime);
                var reason = url is null ? Media.LastError ?? "server" : await Media.WhenReadyAsync(url, () => previewItem == it);
                if (previewItem != it) return;
                if (reason is not null) previewError = MediaStream.Explain(reason);
                else { previewUrl = url; previewMime = "video/stream"; }
            }
            finally { previewLoading = false; StateHasChanged(); await JS.InvokeVoidAsync("ipop.icons"); }
            return;
        }
        if (IsSheetPreviewable(it.Name))
        {
            try
            {
                // Radzen parses the workbook in WASM, so these bytes must come here (no base64 hop). mtime + size give the
                // browser an ETag to revalidate with: reopening an unchanged sheet is a 304, not a second download (F-7).
                if (it.Size > MaxSheetPreviewBytes) { previewError = "This spreadsheet is too large to preview here. Download it to open on your computer."; return; }
                var res2 = await Auth.SendAsync(HttpMethod.Get, $"/api/files/download?server={server}&path={Uri.EscapeDataString(it.Path)}&mtime={it.Mtime}&size={it.Size}");
                if (!res2.IsSuccessStatusCode) { previewError = "Could not load preview."; return; }
                previewSheetBytes = await res2.Content.ReadAsByteArrayAsync();
                previewLoading = false;
                StateHasChanged(); await JS.InvokeVoidAsync("ipop.icons");
                return;
            }
            catch { previewError = "Preview failed."; }
            finally { previewLoading = false; StateHasChanged(); await JS.InvokeVoidAsync("ipop.icons"); }
            return;
        }
        if (GetFileExt(it.Name) == ".xls")
        {
            // Legacy binary Excel: the API converts it to .xlsx so the fixed spreadsheet viewer shows it
            // (cached values, hidden sheets, images). If that fails, fall back to the text-only SheetJS table.
            try
            {
                var conv = await Auth.SendAsync(HttpMethod.Get, $"/api/files/preview?server={server}&path={Uri.EscapeDataString(it.Path)}");
                if (previewItem != it) return;
                if (conv.IsSuccessStatusCode)
                {
                    previewSheetBytes = await conv.Content.ReadAsByteArrayAsync();
                    previewLoading = false;
                    StateHasChanged(); await JS.InvokeVoidAsync("ipop.icons");
                    return;
                }
                // SheetJS fetches the file itself from a signed URL: the bytes never enter the WASM heap.
                var link = await FileLinks.GetAsync(Auth, Http, server, it.Path, FileLinks.Download, it.Size, it.Mtime);
                if (link.Url is null) { previewError = link.Message ?? "Could not load preview."; return; }
                previewLoading = false;
                StateHasChanged();
                await Task.Delay(50);
                var ok = await JS.InvokeAsync<bool>("ipop.renderOffice", link.Url, "xls");
                if (!ok) previewError = "Preview not available - use Download.";
                await JS.InvokeVoidAsync("ipop.icons");
                return;
            }
            catch { previewError = "Preview failed."; }
            finally { previewLoading = false; StateHasChanged(); await JS.InvokeVoidAsync("ipop.icons"); }
            return;
        }
        if (GetFileExt(it.Name) == ".ppt")
        {
            // DevExpress cannot read the binary PowerPoint format: send people to the full view instead of a blank card.
            previewError = "Older PowerPoint (.ppt) files can't be previewed here. Use Open full view to read it, or Download.";
            previewLoading = false;
            return;
        }
        if (IsOfficePreviewable(it.Name))
        {
            // Converted to PDF once on the server (cached by file version); the viewer reads it from a signed URL.
            try
            {
                var link = await FileLinks.GetAsync(Auth, Http, server, it.Path, FileLinks.Preview, it.Size, it.Mtime);
                if (link.Url is null) { previewError = link.Message ?? "Document preview is unavailable."; return; }
                if (previewItem != it) return;
                previewUrl = link.Url;
                previewMime = "application/pdf";
            }
            catch (Exception ex) { previewError = $"Failed to load preview: {ex.Message}"; }
            finally { previewLoading = false; StateHasChanged(); await JS.InvokeVoidAsync("ipop.icons"); }
            return;
        }
        try
        {
            // PDFs open from a URL that ends in the file name (viewer title, tab and "Save" show the real name).
            if (previewMime == "application/pdf" && await Media.ViewFileAsync(server, it.Path, it.Size, it.Mtime) is { } named)
            {
                if (previewItem != it) return;
                previewUrl = named;
                return;
            }
            var link = await FileLinks.GetAsync(Auth, Http, server, it.Path, FileLinks.Inline, it.Size, it.Mtime);
            if (link.Url is null)
            {
                previewError = link.Status == 415 ? "There is no preview for this kind of file. Download it to open on your computer." : link.Message ?? "Could not load preview.";
                return;
            }
            if (previewItem != it) return;
            previewUrl = link.Url;
        }
        catch { previewError = "Preview failed."; }
        finally { previewLoading = false; StateHasChanged(); await JS.InvokeVoidAsync("ipop.icons"); }
    }
    /// The browser could not play this video (AVI/WMV/MKV/HEVC…): fall back to the Download card.
    private void OnPreviewMediaError()
    {
        Media.Forget(previewUrl);
        previewUrl = null;
        previewError = "This video can't be previewed in the browser. Download it to watch.";
    }
    private string BuildExplorerUrl(SynoItemDto it) => $"ipop://open?server={Uri.EscapeDataString(server)}&path={Uri.EscapeDataString(it.Path)}";
    private async Task OpenInExplorer()
    {
        if (previewItem is null) return;
        var url = BuildExplorerUrl(previewItem);
        await JS.InvokeVoidAsync("ipop.openExplorer", url);
        await JS.InvokeVoidAsync("ipop.icons");
    }
    private async Task OpenInExplorerFor(SynoItemDto it)
    {
        previewItem = it;
        await OpenInExplorer();
    }

    private async Task ClosePreview()
    {
        if (mPreviewPushed)
        {
            mPreviewPushed = false;
            try { await JS.InvokeVoidAsync("ipop.mobile.popDetail"); } catch (JSException) { }
        }
        showPreview = false;
        previewItem = null;
        var url = previewUrl;
        previewUrl = null;
        previewMime = null;
        previewError = null;
        previewSheetBytes = null;
        StateHasChanged();
        if (url is not null && !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) await JS.InvokeVoidAsync("ipop.revokePreview");
        await RestorePhoneDetail();
        await JS.InvokeVoidAsync("ipop.icons");
    }

    private static bool IsCoAuthorable(string name) => GetFileExt(name) is ".docx" or ".doc" or ".xlsx" or ".xls" or ".pptx" or ".ppt" or ".rtf";
    /// Office files ONLYOFFICE can show read-only ("Open full view").
    private static bool IsFullViewable(string name) => GetFileExt(name) is ".docx" or ".doc" or ".xlsx" or ".xls" or ".pptx" or ".ppt";
    private string GetFullViewUrl(SynoItemDto it) => GetEditorUrl(it) + "&mode=view";
    private string GetEditorUrl(SynoItemDto it) => $"/files/editor?server={server}&path={Uri.EscapeDataString(it.Path)}";

    private async Task PrintPreview()
    {
        if (previewUrl is null) return;
        await JS.InvokeVoidAsync("ipop.printUrl", previewUrl);
    }

    /// Files up to this size preview as a spreadsheet; Radzen reads them into WASM memory, so bigger ones are downloaded instead.
    private const long MaxSheetPreviewBytes = 30L * 1024 * 1024;

    /// The browser downloads straight from a signed URL (audit item 62, B-6): no byte[] and no base64 string in the tab.
    private async Task Download(SynoItemDto it)
    {
        var link = await FileLinks.GetAsync(Auth, Http, server, it.Path, FileLinks.Download, it.Size, it.Mtime);
        if (link.Url is null) { loadError = link.Message ?? "Download failed."; return; }
        try { await FileLinks.SaveAsync(JS, link.Url, it.Name); }
        catch (JSException) { loadError = "Download failed."; }
    }

}
