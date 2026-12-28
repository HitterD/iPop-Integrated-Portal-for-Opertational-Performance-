// Files page — selection, recycle bin, new folder, rename, move/copy, share links, delete.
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
    private void ToggleSelect(string path)
    {
        if (!selectedPaths.Add(path)) selectedPaths.Remove(path);
    }

    private void ToggleSelectAll(ChangeEventArgs e)
    {
        if ((bool)(e.Value ?? false))
            selectedPaths = DisplayRows().Where(CanAct).Select(x => x.Item.Path).ToHashSet();
        else
            selectedPaths.Clear();
    }

    private void ToggleRecycleBin() => EnterRecycleBin();

    private void EnterRecycleBin()
    {
        isRecycleBin = true;
        isStarredView = false;
        currentPath = "/";
        selectedPaths.Clear();
        _ = Reload();
    }

    private void OpenNewFolderModal()
    {
        newFolderName = "";
        showNewFolderModal = true;
    }

    private async Task CreateFolder()
    {
        if (string.IsNullOrWhiteSpace(newFolderName)) return;
        var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/folder", new { server, path = currentPath, name = newFolderName.Trim() });
        showNewFolderModal = false;
        if (res.IsSuccessStatusCode)
        {
            Toasts.ShowDetailed("Folder Created", $"Folder \"{newFolderName}\" created.", ToastKind.Success, "folder-plus");
            await Reload();
        }
        else
        {
            Toasts.Show(await StoppedTextAsync(res) ?? "Failed to create folder.", ToastKind.Error);
        }
    }

    private void OpenRenameModal(SynoItemDto it)
    {
        renameTargetItem = it;
        renameTargetName = it.Name;
        showRenameModal = true;
    }

    private async Task SaveRename()
    {
        if (renameTargetItem is null || string.IsNullOrWhiteSpace(renameTargetName)) return;
        var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/rename", new { server, path = renameTargetItem.Path, name = renameTargetName.Trim() });
        showRenameModal = false;
        if (res.IsSuccessStatusCode)
        {
            Toasts.ShowDetailed("Renamed", $"Item renamed to \"{renameTargetName}\".", ToastKind.Success, "edit-3");
            await Reload();
        }
        else
        {
            Toasts.Show(await StoppedTextAsync(res) ?? "Failed to rename item.", ToastKind.Error);
        }
    }

    private void OpenMoveCopyModal(SynoItemDto it)
    {
        moveCopyPaths = [it.Path];
        targetServer = server;
        targetDestDir = currentPath;
        moveCopyMode = "copy";
        showMoveCopyModal = true;
    }

    private void OpenMoveCopySelected()
    {
        moveCopyPaths = selectedPaths.ToList();
        targetServer = server;
        targetDestDir = currentPath;
        moveCopyMode = "copy";
        showMoveCopyModal = true;
    }

    private async Task ExecuteMoveCopy()
    {
        showMoveCopyModal = false;
        // Paste can bring items from another site (Ctrl+X on SPJ, Ctrl+V on JTB): the source is the clipboard's site then.
        var source = moveCopySource ?? server;
        moveCopySource = null;
        if (moveCopyPaths.Count == 0 || string.IsNullOrWhiteSpace(targetDestDir)) return;

        if (targetServer.Equals(source, StringComparison.OrdinalIgnoreCase) && source == server)
        {
            // Nothing is overwritten silently: every name that is already taken is asked about first (B-4).
            var verb = moveCopyMode == "move" ? ConflictVerb.Move : ConflictVerb.Copy;
            var placed = await PlaceWithConflictsAsync(verb, moveCopyPaths, targetDestDir.Trim());
            if (placed is null) return;
            if (placed.Paths.Count > 0)
            {
                if (verb == ConflictVerb.Move) await LeaveItemsAsync(placed.Paths);
                Toasts.ShowDetailed("Completed", placed.Text(verb == ConflictVerb.Move ? "moved" : "copied"), ToastKind.Success, "folder-check");
            }
            selectedPaths.Clear();
            await Reload(bypassCache: true);
        }
        else
        {
            var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/transfer", new { sourceServer = source, paths = moveCopyPaths, destServer = targetServer, destDir = targetDestDir, mode = moveCopyMode });
            if (res.IsSuccessStatusCode)
            {
                Toasts.ShowDetailed("Transfer Started", "Cross-server file transfer queued.", ToastKind.Success, "upload-cloud");
                selectedPaths.Clear();
                try
                {
                    var started = await res.Content.ReadFromJsonAsync<TransferStarted>();
                    if (started is not null && started.OperationId != Guid.Empty)
                        TrackTransfer(started.OperationId, moveCopyMode, targetServer, moveCopyPaths.Count);
                }
                catch { /* progress is cosmetic; the finish event still reloads */ }
            }
            else
            {
                Toasts.Show("Could not initiate cross-server transfer.", ToastKind.Error);
            }
        }
    }

    /// Micro-interaction #9: rows that leave this folder (delete, move, restore) slide out, then drop
    /// out of the local listing so the reload that follows cannot flash them back in.
    private async Task LeaveItemsAsync(IEnumerable<string> paths)
    {
        var gone = paths.ToHashSet(StringComparer.Ordinal);
        if (gone.Count == 0) return;
        var keys = DisplayRows().Where(r => r.Server == server && gone.Contains(r.Item.Path)).Select(r => r.Key).Take(40).ToList();
        if (keys.Count > 0 && fx is not null)
        {
            try { await fx.InvokeVoidAsync("leaveItems", keys); }
            catch (JSException) { /* motion is decoration */ }
        }
        items = items.Where(i => !gone.Contains(i.Path)).ToList();
        // Reload() paints the cached listing first; trim it too, or the rows flash back for a moment.
        if (FileStateService.TryGetCachedItems(server, currentPath, out var cached))
            FileStateService.SetCachedItems(server, currentPath, cached.Where(i => !gone.Contains(i.Path)).ToList());
        StateHasChanged();
    }

    private async Task OpenShareModal(SynoItemDto it)
    {
        shareTargetItem = it;
        existingShareLinks = [];
        showShareModal = true;
        try
        {
            var links = await Auth.GetAsync<List<SynoShareLink>>($"/api/files/sharing?server={server}&path={Uri.EscapeDataString(it.Path)}");
            existingShareLinks = links ?? [];
        }
        catch { }
    }

    private async Task CreateShareLink()
    {
        if (shareTargetItem is null) return;
        var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/sharing", new { server, path = shareTargetItem.Path, expiresInDays = 14 });
        if (res.IsSuccessStatusCode)
        {
            var l = await res.Content.ReadFromJsonAsync<SynoShareLink>();
            if (l != null) existingShareLinks = [l];
            Toasts.ShowDetailed("Link Created", "QuickConnect link generated.", ToastKind.Success, "link");
        }
    }

    private async Task CopyShareUrl(string url)
    {
        await JS.InvokeVoidAsync("navigator.clipboard.writeText", url);
        Toasts.ShowDetailed("Copied", "Share link copied to clipboard.", ToastKind.Success, "copy");
    }

    private async Task DeleteShareLink(string shareId)
    {
        var res = await Auth.SendAsync(HttpMethod.Delete, $"/api/files/sharing?server={server}&shareId={Uri.EscapeDataString(shareId)}");
        if (res.IsSuccessStatusCode)
        {
            existingShareLinks.RemoveAll(l => l.Id == shareId);
            Toasts.ShowDetailed("Removed", "Share link deleted.", ToastKind.Success, "trash-2");
        }
    }

    private async Task DeleteSingle(SynoItemDto it)
    {
        var ok = await Confirm.AskAsync("Move to Recycle Bin?", $"Move \"{it.Name}\" to Recycle Bin?", "Move to Bin");
        if (!ok) return;

        var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/delete", new { server, paths = new[] { it.Path } });
        if (res.IsSuccessStatusCode)
        {
            await LeaveItemsAsync([it.Path]);
            Toasts.ShowDetailed("Deleted", $"\"{it.Name}\" moved to Recycle Bin.", ToastKind.Success, "trash-2");
            await Reload();
        }
        else await ShowStoppedDeleteAsync(res);
    }

    private async Task DeleteSelected()
    {
        if (selectedPaths.Count == 0) return;
        var ok = await Confirm.AskAsync("Move items to Recycle Bin?", $"Move {selectedPaths.Count} item(s) to Recycle Bin?", "Move to Bin");
        if (!ok) return;

        var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/delete", new { server, paths = selectedPaths.ToArray() });
        if (res.IsSuccessStatusCode)
        {
            await LeaveItemsAsync(selectedPaths);
            Toasts.ShowDetailed("Deleted", $"{selectedPaths.Count} items moved to Recycle Bin.", ToastKind.Success, "trash-2");
            selectedPaths.Clear();
            await Reload();
        }
        else await ShowStoppedDeleteAsync(res);
    }

    private async Task DeleteSinglePermanently(SynoItemDto it)
    {
        var ok = await Confirm.AskAsync("Delete permanently?", $"\"{it.Name}\" will be permanently removed.", "Delete forever", danger: true);
        if (!ok) return;

        var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/delete", new { server, paths = new[] { it.Path } });
        if (res.IsSuccessStatusCode)
        {
            await LeaveItemsAsync([it.Path]);
            Toasts.ShowDetailed("Deleted", $"\"{it.Name}\" permanently deleted.", ToastKind.Success, "trash-2");
            await Reload();
        }
        else await ShowStoppedDeleteAsync(res);
    }

    private async Task DeleteSelectedPermanently()
    {
        if (selectedPaths.Count == 0) return;
        var ok = await Confirm.AskAsync("Delete permanently?", $"{selectedPaths.Count} item(s) will be permanently deleted.", "Delete forever", danger: true);
        if (!ok) return;

        var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/delete", new { server, paths = selectedPaths.ToArray() });
        if (res.IsSuccessStatusCode)
        {
            await LeaveItemsAsync(selectedPaths);
            Toasts.ShowDetailed("Deleted", $"{selectedPaths.Count} items permanently deleted.", ToastKind.Success, "trash-2");
            selectedPaths.Clear();
            await Reload();
        }
        else await ShowStoppedDeleteAsync(res);
    }

    /// <summary>The API's text when it stopped because the NAS account was changed meanwhile, else null.</summary>
    private static async Task<string?> StoppedTextAsync(HttpResponseMessage res)
    {
        try
        {
            var json = await res.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            return json.TryGetProperty("reason", out var r) && r.GetString() == NasFailure.AccountChanged.Code() ? json.GetProperty("message").GetString() : null;
        }
        catch { return null; }
    }

    private async Task ShowStoppedDeleteAsync(HttpResponseMessage res)
    {
        if (await StoppedTextAsync(res) is not { } text) return;
        Toasts.Show(text, ToastKind.Error);
        await Reload(bypassCache: true);   // some items may be gone already
    }

    private static async Task<string> ErrorTextAsync(HttpResponseMessage res, string fallback)
    {
        try
        {
            var json = await res.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            if (json.TryGetProperty("message", out var m) && !string.IsNullOrWhiteSpace(m.GetString())) return m.GetString()!;
        }
        catch { }
        return fallback;
    }

    private async Task DownloadSelectedZip()
    {
        if (selectedPaths.Count == 0) return;
        try
        {
            // The API builds the zip and answers with a signed URL; the browser downloads it itself (no byte[] or base64 in the tab).
            var res = await Auth.SendAsync(HttpMethod.Post, "/api/files/bulk-download-ticket", new { server, paths = selectedPaths.ToArray() });
            if (res.IsSuccessStatusCode)
            {
                var ticket = await res.Content.ReadFromJsonAsync<FileLinks.Ticket>();
                if (ticket?.Url is not { Length: > 0 } url) { Toasts.Show("Could not create the ZIP archive.", ToastKind.Error); return; }
                await FileLinks.SaveAsync(JS, new Uri(Http.BaseAddress!, url).ToString(), "");
                Toasts.ShowDetailed("Download Ready", "ZIP archive downloaded.", ToastKind.Success, "download");
            }
            else
            {
                Toasts.Show(await ErrorTextAsync(res, "Could not create the ZIP archive."), ToastKind.Error);
            }
        }
        catch { Toasts.Show("Could not create the ZIP archive.", ToastKind.Error); }
    }
}
