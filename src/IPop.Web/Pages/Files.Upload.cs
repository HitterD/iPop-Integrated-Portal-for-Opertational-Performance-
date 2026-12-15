// Files page — uploads (XHR in js/files.js for byte progress), with the name-conflict check up front.
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are
// restated in each part.
using System.Net.Http.Json;
using IPop.Web.Components;
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    /// <summary>
    /// What js/files.js uploads: <c>Send</c> are the indexes of the files to send (skipped ones are left out) and
    /// <c>Modes</c> says per sent file how a name that is already taken is handled ("", "replace", "replace-nobin" or "keep").
    /// </summary>
    public sealed record UploadPlan(string Url, string Server, string Path, int[] Send, string[] Modes);

    private sealed class UploadFile(string name, long size)
    {
        public string Name { get; } = name;
        public long Size { get; } = size;
        public long Sent { get; set; }
        public bool? Ok { get; set; }
        public string? Error { get; set; }
    }

    private List<UploadFile> uploads = [];
    private string uploadSite = "", uploadDir = "";
    private bool uploadCancelled, uploadChecking;
    private int uploadSkipped;

    private async Task PickFiles()
    {
        if (fx is not null) await fx.InvokeVoidAsync("pickFiles");
    }

    private long UploadTotal => uploads.Sum(u => u.Size);
    private long UploadSent => uploads.Sum(u => u.Ok == true ? u.Size : u.Sent);
    private int UploadPercent => UploadTotal == 0 ? 0 : (int)(UploadSent * 100 / UploadTotal);

    [JSInvokable]
    public async Task<UploadPlan?> BeginUpload(string[] names, long[] sizes, long[] modified, string destServer, string destPath)
    {
        var site = string.IsNullOrEmpty(destServer) ? server : destServer;
        var dir = string.IsNullOrEmpty(destPath) ? currentPath : destPath;
        if (uploading || uploadChecking) { Toasts.Show("An upload is already running.", ToastKind.Info); return null; }
        if (dir == "/" || (string.IsNullOrEmpty(destPath) && (isRecycleBin || isStarredView || isRecentView)) || (site == server && needsCredential))
        {
            Toasts.Show("Open a folder first, then upload into it.", ToastKind.Info);
            return null;
        }
        var tooBig = names.Where((_, i) => sizes[i] > MaxUploadBytes).ToList();
        if (tooBig.Count > 0)
        {
            Toasts.Show($"{tooBig[0]} is larger than 100 MB. Copy big files with File Explorer.", ToastKind.Error);
            return null;
        }

        // Nothing is overwritten silently (B-4): ask about every name that is already there before a byte is sent.
        string[]? modes;
        uploadChecking = true;
        try
        {
            modes = await FileConflictFlow.PlanUploadAsync(names, sizes, modified, DestLabel(dir),
                async taken => await CheckConflictsAsync(site, taken, dir, move: true, namesOnly: true), AskConflict);
        }
        catch (FilesCheckException ex) { Toasts.Show(ex.Message, ToastKind.Error); return null; }
        finally { uploadChecking = false; }
        if (modes is null) return null; // "Stop upload": nothing was sent

        var send = Enumerable.Range(0, names.Length).Where(i => modes[i] != "skip").ToArray();
        uploadSkipped = names.Length - send.Length;
        if (send.Length == 0)
        {
            Toasts.Show("Nothing was uploaded: you skipped every file.", ToastKind.Info);
            return null;
        }
        uploads = send.Select(i => new UploadFile(names[i], sizes[i])).ToList();
        uploadSite = site;
        uploadDir = dir;
        uploadCancelled = false;
        uploading = true;
        StateHasChanged();
        return new UploadPlan(new Uri(Http.BaseAddress!, "/api/files/upload").ToString(), site, dir, send,
            send.Select(i => modes[i] is "replace" or "keep" or "replace-nobin" ? modes[i] : "").ToArray());
    }

    private const long MaxUploadBytes = 100L * 1024 * 1024;

    [JSInvokable]
    public async Task<string?> UploadToken(bool refresh)
    {
        if (refresh) await Auth.TryRestoreAsync();
        return Auth.AccessToken;
    }

    [JSInvokable]
    public void UploadProgress(int index, long sent)
    {
        if (index < 0 || index >= uploads.Count) return;
        uploads[index].Sent = sent;
        StateHasChanged();
    }

    [JSInvokable]
    public void UploadFileDone(int index, bool ok, int status, string error)
    {
        if (index < 0 || index >= uploads.Count) return;
        var u = uploads[index];
        u.Ok = ok;
        if (ok) u.Sent = u.Size;
        else u.Error = status switch
        {
            0 => string.IsNullOrEmpty(error) ? "Network error" : error,
            401 => "Sign in to this site again",
            409 => string.IsNullOrEmpty(error) ? "A file with this name appeared meanwhile" : error,
            413 => "Too large",
            _ => string.IsNullOrEmpty(error) ? $"Failed ({status})" : error,
        };
        StateHasChanged();
    }

    [JSInvokable]
    public async Task EndUpload(bool cancelled)
    {
        uploadCancelled = cancelled;
        var ok = uploads.Count(u => u.Ok == true);
        var failed = uploads.Where(u => u.Ok == false).ToList();
        FileStateService.InvalidateFolder(uploadSite, uploadDir);
        if (failed.Count == 0 && !cancelled)
        {
            uploading = false;
            var skipped = uploadSkipped > 0 ? $" {uploadSkipped} skipped." : "";
            Toasts.ShowDetailed("Uploaded", (ok == 1 ? $"{uploads[0].Name} is in {ShareName(uploadDir)}." : $"{ok} files uploaded to {ShareName(uploadDir)}.") + skipped, ToastKind.Success, "check");
        }
        // Failures keep the panel open so the user can read which file and why.
        StateHasChanged();
        if (uploadSite == server && uploadDir == currentPath) await Reload(bypassCache: true);
    }

    private async Task CancelUpload()
    {
        if (fx is not null) await fx.InvokeVoidAsync("cancelUpload");
    }

    private void DismissUploads()
    {
        uploading = false;
        uploads = [];
    }
}
